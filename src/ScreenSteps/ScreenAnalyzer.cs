using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace ScreenSteps;

internal sealed class ScreenAnalyzer
{
    private readonly SourceCatalog _catalog;
    private readonly Options _options;
    private readonly BindingsConfig _bindings;
    private readonly Queue<SourceMember> _queue = new Queue<SourceMember>();
    private readonly Dictionary<string, SourceMember> _selected = new Dictionary<string, SourceMember>();
    private readonly HashSet<string> _initializations = new HashSet<string>();
    private readonly HashSet<string> _constructed = new HashSet<string>();
    private readonly HashSet<string> _markupVisited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _bindingNames = new HashSet<string>();
    private readonly HashSet<string> _preserved = new HashSet<string>();
    private ScreenReport _report = null!;
    private string _webRoot = "";
    private bool _bindAll;
    private HashSet<string>? BindingSelection => _bindAll || _bindingNames.Count == 0 ? null : _bindingNames;
    private static readonly HashSet<string> Lifecycle = new HashSet<string>(new[] {
        "PreInit", "Init", "InitComplete", "PreLoad", "Load", "LoadComplete", "PreRender", "PreRenderComplete", "SaveStateComplete", "Unload", "Error", "DataBinding", "Disposed" });

    public ScreenAnalyzer(SourceCatalog catalog, Options options, BindingsConfig bindings)
    { _catalog = catalog; _options = options; _bindings = bindings; }

    public ScreenReport Analyze(string page)
    {
        _report = new ScreenReport { Page = Paths.Relative(_catalog.Root, page), PagePath = page };
        _webRoot = _catalog.WebRoot(page);
        try
        {
            foreach (var issue in _catalog.LoadIssues) Issue(issue);
            VisitMarkup(page, 0);
            foreach (var pair in _bindings.PageFiles)
                if (pair.Key.Equals(_report.Page, StringComparison.OrdinalIgnoreCase) || pair.Key.Equals(Paths.Relative(_webRoot, page), StringComparison.OrdinalIgnoreCase))
                    foreach (var file in pair.Value) VisitMarkup(MarkupFile.Resolve(page, _webRoot, file), 2);
            if (_options.IncludeAppCommon) AddApplicationCommon();
            foreach (var name in _bindings.PreserveTypes)
            {
                var types = _catalog.FindTypes(name).ToArray();
                if (types.Length == 0) Issue("PreserveTypesの型が見つかりません: " + name);
                foreach (var type in types) PreserveData(type, null, "補足設定のDTO保持");
            }
            while (_queue.Count > 0) Process(_queue.Dequeue());
            foreach (var group in _selected.Values.SelectMany(m => m.Declarations.Select(d => Tuple.Create(m, d.Item1, d.Item2)))
                .Where(d => !d.Item3.Synthetic && File.Exists(d.Item3.Path) && !_options.Excluded(d.Item3.Path))
                .GroupBy(d => d.Item3.Path, StringComparer.OrdinalIgnoreCase))
            {
                var context = group.First().Item3;
                var file = ExtractedFile.CSharp(context, group.Select(d => d.Item2),
                    _report.FileRanks.TryGetValue(group.Key, out var rank) ? rank : 4);
                file.Reasons.AddRange(group.Select(d => _report.Reasons.TryGetValue(d.Item1.Key, out var why) ? d.Item1.Display + " ← " + why : d.Item1.Display).Distinct());
                _report.Files.Add(file);
            }
            _report.Files = _report.Files.OrderBy(f => f.Rank).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (!_report.Files.Any()) { _report.Failed = true; Issue("出力対象のファイルがありません。"); }
        }
        catch (Exception ex) { _report.Failed = true; Issue(ex.Message); Console.Error.WriteLine(ex.ToString()); }
        return _report;
    }

    private void Issue(string text) => _report.Issues.Add(text);
    private void At(SourceContext ctx, SyntaxNode node, string text)
    {
        string path = ctx.MarkupPath ?? ctx.Path;
        int line = ctx.Tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
        Issue(Paths.Relative(_catalog.Root, path) + (ctx.Synthetic ? " (画面内C#)" : ":" + line) + " " + text);
    }

    private void VisitMarkup(string path, int rank)
    {
        path = Path.GetFullPath(path);
        if (path.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase)) rank = 3;
        else if (path.EndsWith(".master", StringComparison.OrdinalIgnoreCase)) rank = 2;
        if (!_markupVisited.Add(path)) return;
        if (!File.Exists(path)) { Issue("関連画面ファイルがありません: " + path); return; }
        if (!_catalog.Markup.TryGetValue(path, out var f)) f = MarkupFile.Read(path, _webRoot, _options);
        foreach (var name in f.BindingNames) _bindingNames.Add(name);
        _bindAll |= f.AutoBindAll;
        if (!_options.Excluded(path)) _report.Files.Add(ExtractedFile.Markup(f, rank));
        if (f.Directive.TryGetValue("Language", out var language) && !language.Equals("C#", StringComparison.OrdinalIgnoreCase) && !language.Equals("cs", StringComparison.OrdinalIgnoreCase))
            Issue("C#以外のサーバー言語は対象外です: " + path);
        string? codeBehind = null;
        foreach (var attribute in new[] { "CodeBehind", "CodeFile", "Src" })
            if (f.Directive.TryGetValue(attribute, out var cb)) { codeBehind = MarkupFile.Resolve(path, _webRoot, cb); _report.FileRanks[codeBehind] = rank == 0 ? 1 : rank; break; }
        var roots = _catalog.FindTypes(f.TypeName).ToList();
        if (f.SyntheticType != null) roots.AddRange(_catalog.FindTypes(f.SyntheticType));
        if (roots.Count == 0 && codeBehind != null)
            roots.AddRange(_catalog.Types.Where(t => t.DeclaringSyntaxReferences.Any(r => string.Equals(r.SyntaxTree.FilePath, codeBehind, StringComparison.OrdinalIgnoreCase))));
        if (roots.Count == 0 && (f.TypeName.Length > 0 || codeBehind != null))
            Issue("画面クラスのソースが見つかりません: " + path + " / " + f.TypeName);
        foreach (var root in roots.GroupBy(SourceCatalog.Key).Select(g => g.First())) PageRoot(root, f, path);
        foreach (var name in f.ItemTypes)
            foreach (var t in _catalog.FindTypes(name)) PreserveData(t, BindingSelection, "ItemTypeの画面バインド");
        var controls = new List<Tuple<string, Dictionary<string, string>>>(f.ServerControls);
        foreach (var registration in TextFiles.ConfigElements(_webRoot, Path.GetDirectoryName(path)!, "controls").SelectMany(e => e.Elements("add")))
        {
            string prefix = (string?)registration.Attribute("tagPrefix") ?? "";
            string ns = (string?)registration.Attribute("namespace") ?? "";
            string tagName = (string?)registration.Attribute("tagName") ?? "";
            foreach (Match tag in MarkupFile.Tags.Matches(f.Text).Cast<Match>().Where(t => t.Groups["tag"].Value.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase)))
            {
                string localName = tag.Groups["tag"].Value.Substring(prefix.Length + 1);
                if (ns.Length > 0) controls.Add(Tuple.Create(ns + "." + localName, MarkupFile.Attrs(tag.Groups["attrs"].Value)));
                if (localName.Equals(tagName, StringComparison.OrdinalIgnoreCase) && registration.Attribute("src") is XAttribute src) VisitMarkup(MarkupFile.Resolve(path, _webRoot, src.Value), 3);
            }
        }
        foreach (var control in controls)
        foreach (var type in _catalog.FindTypes(control.Item1))
        {
            PageRoot(type, new MarkupFile(), path);
            foreach (var name in control.Item2.Keys)
                foreach (var property in type.GetMembers(name).OfType<IPropertySymbol>()) Add(property, "画面から設定するコントロールのプロパティ");
        }
        foreach (var pair in f.DataMethods)
        {
            var types = _catalog.FindTypes(pair.Item1).ToArray();
            if (types.Length == 0) Issue("データソースの自作型を特定できません: " + pair.Item1);
            foreach (var type in types)
            {
                Construct(type, "画面のデータソース生成");
                var methods = type.GetMembers(pair.Item2).OfType<IMethodSymbol>().ToArray();
                if (methods.Length == 0) Issue("データソースのメソッドが見つかりません: " + pair.Item1 + "." + pair.Item2);
                foreach (var method in methods) { Add(method, path + " のデータソース指定"); PreserveData(method.ReturnType, BindingSelection, "データソースの画面バインド"); }
            }
        }
        foreach (var related in f.Related) VisitMarkup(related, 2);
        if (!f.Directive.ContainsKey("MasterPageFile"))
        {
            var master = TextFiles.ConfigElements(_webRoot, Path.GetDirectoryName(path)!, "pages")
                .Select(e => (string?)e.Attribute("masterPageFile")).LastOrDefault(v => v != null);
            if (!string.IsNullOrWhiteSpace(master) && path.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase)) VisitMarkup(MarkupFile.Resolve(path, _webRoot, master!), 2);
        }
        if (_options.IncludeCss) foreach (var css in f.Css) VisitCss(path, css);
    }

    private void PageRoot(INamedTypeSymbol type, MarkupFile f, string path)
    {
        Add(type, "画面クラス: " + path);
        Construct(type, "Web Formsによる画面生成");
        foreach (var t in new[] { type }.Concat(SourceCatalog.Bases(type)).Where(t => _catalog.Find(t) != null))
        foreach (var method in t.GetMembers().OfType<IMethodSymbol>())
            if (method.IsOverride || f.Handlers.Contains(method.Name) || method.Name == "__ScreenStepsMarkup" ||
                (f.AutoEvents && method.Name.StartsWith("Page_", StringComparison.Ordinal) && Lifecycle.Contains(method.Name.Substring(5))))
                Add(method, "画面イベント・ライフサイクル: " + path);
        foreach (var handler in f.Handlers)
            if (!new[] { type }.Concat(SourceCatalog.Bases(type)).Any(t => t.GetMembers(handler).OfType<IMethodSymbol>().Any()))
                Issue("画面イベントのメソッドが見つかりません: " + path + " / " + handler);
    }

    private void AddApplicationCommon()
    {
        string global = Path.Combine(_webRoot, "Global.asax");
        if (File.Exists(global))
        {
            VisitMarkup(global, 5);
            if (_catalog.Markup.TryGetValue(global, out var f))
                foreach (var type in _catalog.FindTypes(f.TypeName))
                    foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(m => m.Name.StartsWith("Application_", StringComparison.Ordinal) || m.Name.StartsWith("Session_", StringComparison.Ordinal)))
                        Add(method, "アプリ共通イベント");
        }
        foreach (var container in TextFiles.ConfigElements(_webRoot, Path.GetDirectoryName(_report.PagePath)!, "httpModules")
            .Concat(TextFiles.ConfigElements(_webRoot, Path.GetDirectoryName(_report.PagePath)!, "modules")))
        foreach (var add in container.Elements("add"))
        foreach (var type in _catalog.FindTypes((string?)add.Attribute("type") ?? ""))
        {
            Construct(type, "登録されたHTTPモジュール");
            foreach (var m in type.GetMembers().OfType<IMethodSymbol>()) Add(m, "HTTPモジュール");
        }
    }

    private void VisitCss(string from, string reference)
    {
        if (reference.StartsWith("//") || Regex.IsMatch(reference, @"^\w+:")) return;
        string path = MarkupFile.Resolve(from, _webRoot, reference);
        if (!_markupVisited.Add(path) || _options.Excluded(path)) return;
        if (!File.Exists(path)) { Issue("CSSがありません: " + path); return; }
        string text = TextFiles.Read(path, _options.Encoding);
        _report.Files.Add(ExtractedFile.Plain(path, text, "CSS", 6));
        foreach (Match m in Regex.Matches(text, @"@import\s+(?:url\(\s*)?[""'](?<path>[^""']+)[""']", RegexOptions.IgnoreCase)) VisitCss(path, m.Groups["path"].Value);
    }

    private void Add(ISymbol? symbol, string reason)
    {
        if (symbol == null) return;
        if (symbol is IAliasSymbol alias) { Add(alias.Target, reason); return; }
        if (symbol is IArrayTypeSymbol array) { Add(array.ElementType, reason); return; }
        if (symbol is IPointerTypeSymbol pointer) { Add(pointer.PointedAtType, reason); return; }
        if (symbol is IParameterSymbol parameter) { Add(parameter.Type, reason); return; }
        if (symbol is ILocalSymbol local) { Add(local.Type, reason); return; }
        if (symbol is ITypeParameterSymbol tp) { foreach (var constraint in tp.ConstraintTypes) Add(constraint, reason); return; }
        if (symbol is INamedTypeSymbol named) foreach (var argument in named.TypeArguments.Where(a => a is not ITypeParameterSymbol)) Add(argument, reason);
        if (symbol is IMethodSymbol genericMethod) foreach (var argument in genericMethod.TypeArguments.Where(a => a is not ITypeParameterSymbol)) Add(argument, reason);
        var source = _catalog.Find(symbol);
        if (source == null)
        {
            // Implicit constructors still execute initializers and the base constructor.
            if (symbol is IMethodSymbol implicitCtor && implicitCtor.IsImplicitlyDeclared && implicitCtor.MethodKind == MethodKind.Constructor && _catalog.Find(implicitCtor.ContainingType) != null)
            {
                Add(implicitCtor.ContainingType, reason);
                Initializers(implicitCtor.ContainingType, false);
                Add(implicitCtor.ContainingType.BaseType?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 0), reason);
            }
            return;
        }
        if (_selected.ContainsKey(source.Key)) return;
        _selected[source.Key] = source; _report.Reasons[source.Key] = reason; _queue.Enqueue(source);
    }

    private void Initializers(INamedTypeSymbol type, bool isStatic)
    {
        if (!_initializations.Add(SourceCatalog.Key(type) + ":" + isStatic)) return;
        if (isStatic) foreach (var ctor in type.StaticConstructors) Add(ctor, "型の静的初期化");
        foreach (var field in type.GetMembers().Where(m => m.IsStatic == isStatic))
            if (field.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax v && v.Initializer != null || r.GetSyntax() is PropertyDeclarationSyntax p && p.Initializer != null))
                Add(field, "型のフィールド・プロパティ初期化");
    }
    private void Construct(INamedTypeSymbol type, string reason)
    {
        if (!_constructed.Add(SourceCatalog.Key(type))) return;
        Add(type, reason);
        foreach (var ctor in type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public || c.Parameters.Length == 0))
        {
            Add(ctor, reason);
            if (reason.StartsWith("DI", StringComparison.Ordinal))
                foreach (var parameter in ctor.Parameters.Select(p => p.Type).OfType<INamedTypeSymbol>())
                    foreach (var implementation in _catalog.Candidates(parameter)) Construct(implementation, "DIコンストラクタ注入");
        }
        Initializers(type, false); Initializers(type, true);
    }

    private void Process(SourceMember member)
    {
        var symbol = member.Symbol;
        if (symbol.ContainingType != null) Add(symbol.ContainingType, "宣言元: " + member.Display);
        if (symbol is INamedTypeSymbol type)
        {
            Add(type.BaseType, "基底クラス: " + member.Display);
            foreach (var iface in type.Interfaces) Add(iface, "インターフェース: " + member.Display);
            if (type.TypeKind == TypeKind.Interface || type.TypeKind == TypeKind.Enum || type.TypeKind == TypeKind.Delegate)
                foreach (var m in type.GetMembers()) Add(m, "型定義の構成メンバー: " + member.Display);
            foreach (var iface in type.AllInterfaces)
            foreach (var requirement in iface.GetMembers())
                Add(type.FindImplementationForInterfaceMember(requirement), "インターフェースの実装維持: " + member.Display);
            if (!type.IsAbstract)
                foreach (var m in type.GetMembers().Where(m => m is IMethodSymbol mm && mm.OverriddenMethod?.IsAbstract == true || m is IPropertySymbol pp && pp.OverriddenProperty?.IsAbstract == true || m is IEventSymbol ee && ee.OverriddenEvent?.IsAbstract == true))
                    Add(m, "継承した実装の維持: " + member.Display);
        }
        if (symbol.IsStatic && symbol.ContainingType != null) Initializers(symbol.ContainingType, true);
        if (symbol is IMethodSymbol method)
        {
            Add(method.ReturnType, "戻り値: " + member.Display);
            foreach (var p in method.Parameters) Add(p.Type, "引数: " + member.Display);
            if (method.MethodKind == MethodKind.Constructor)
            {
                Initializers(method.ContainingType, false); Initializers(method.ContainingType, true);
                foreach (var declaration in member.Declarations)
                    if (declaration.Item1 is ConstructorDeclarationSyntax cd && cd.Initializer == null)
                        Add(method.ContainingType.BaseType?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == 0), "暗黙の基底コンストラクタ");
            }
        }
        if (symbol is IPropertySymbol property) Add(property.Type, "プロパティ型: " + member.Display);
        if (symbol is IFieldSymbol fieldSymbol) Add(fieldSymbol.Type, "フィールド型: " + member.Display);
        if (symbol is IEventSymbol eventSymbol) Add(eventSymbol.Type, "イベント型: " + member.Display);
        bool hasManual = _bindings.Members.TryGetValue(symbol.GetDocumentationCommentId() ?? member.Display, out var targets) || _bindings.Members.TryGetValue(member.Display, out targets);
        if (hasManual)
            foreach (var target in targets!)
            {
                var found = _catalog.FindReferences(target).ToArray();
                if (found.Length == 0) Issue("Membersの参照先が見つかりません: " + target);
                foreach (var dependency in found) Add(dependency.Symbol, "補足設定: " + member.Display);
            }
        foreach (var declaration in member.Declarations)
        {
            SyntaxNode syntax = declaration.Item1;
            var ctx = declaration.Item2;
            if (syntax is VariableDeclaratorSyntax && syntax.Parent?.Parent is BaseFieldDeclarationSyntax fullField) syntax = fullField;
            var nodes = symbol is INamedTypeSymbol && syntax is TypeDeclarationSyntax td
                ? td.ChildNodes().Where(n => n is not MemberDeclarationSyntax).SelectMany(n => n.DescendantNodesAndSelf())
                : syntax.DescendantNodesAndSelf();
            var scanNodes = nodes.ToArray();
            foreach (var node in scanNodes) Scan(node, ctx, member, hasManual);
            var operationRoots = new HashSet<IOperation>();
            foreach (var node in scanNodes)
            {
                var operation = ctx.Model.GetOperation(node);
                if (operation == null) continue;
                while (operation.Parent != null && syntax.Span.Contains(operation.Parent.Syntax.Span)) operation = operation.Parent;
                if (operationRoots.Add(operation)) new Dependencies(this, member, ctx, hasManual).Visit(operation);
            }
            // Report source errors only for retained declarations. Excluded source is still analyzed.
            foreach (var error in ctx.Model.GetDiagnostics(syntax.Span).Where(d => d.Severity == DiagnosticSeverity.Error &&
                (syntax is not TypeDeclarationSyntax diagnosticType || !diagnosticType.Members.Any(m => m.Span.Contains(d.Location.SourceSpan)))).Take(8))
                At(ctx, syntax, error.Id + " " + error.GetMessage());
        }
    }

    // The operation tree includes compiler-inserted user-defined conversions and
    // initializer calls which are not visible as ordinary invocation syntax.
    private sealed class Dependencies : OperationWalker
    {
        private readonly ScreenAnalyzer _a;
        private readonly SourceMember _owner;
        private readonly SourceContext _context;
        private readonly bool _hasManual;
        public Dependencies(ScreenAnalyzer analyzer, SourceMember owner, SourceContext context, bool hasManual)
        { _a = analyzer; _owner = owner; _context = context; _hasManual = hasManual; }
        public override void Visit(IOperation? operation)
        {
            if (operation == null) return;
            string reason = _owner.Display;
            _a.Add(operation.Type, reason);
            switch (operation)
            {
                case IInvocationOperation invocation:
                    _a.Add(invocation.TargetMethod, reason);
                    if (invocation.IsVirtual) _a.Dispatch(invocation.TargetMethod, reason);
                    break;
                case IObjectCreationOperation creation: _a.Add(creation.Constructor, reason); break;
                case IMethodReferenceOperation method: _a.Add(method.Method, reason); break;
                case IPropertyReferenceOperation property: _a.Add(property.Property, reason); break;
                case IFieldReferenceOperation field: _a.Add(field.Field, reason); break;
                case IEventReferenceOperation @event: _a.Add(@event.Event, reason); break;
                case IConversionOperation conversion: _a.Add(conversion.OperatorMethod, reason); break;
                case IBinaryOperation binary: _a.Add(binary.OperatorMethod, reason); break;
                case IUnaryOperation unary: _a.Add(unary.OperatorMethod, reason); break;
                case ICompoundAssignmentOperation compound: _a.Add(compound.OperatorMethod, reason); break;
                case IIncrementOrDecrementOperation increment: _a.Add(increment.OperatorMethod, reason); break;
                case IDynamicMemberReferenceOperation dynamicMember when dynamicMember.Parent is not IDynamicInvocationOperation:
                    if (dynamicMember.Syntax is MemberAccessExpressionSyntax access)
                    {
                        bool found = false;
                        foreach (var type in _a.RuntimeTypes(access.Expression, _context, new HashSet<ISymbol>(SymbolEqualityComparer.Default)))
                            foreach (var member in type.GetMembers(dynamicMember.MemberName)) { _a.Add(member, "dynamicメンバー参照: " + reason); found = true; }
                        if (!found && !_hasManual) _a.At(_context, access, "dynamicメンバーの参照先をMembersで指定してください。");
                    }
                    break;
            }
            base.Visit(operation);
        }
    }

    private void Scan(SyntaxNode node, SourceContext ctx, SourceMember owner, bool hasManual)
    {
        string reason = owner.Display;
        if (node is ExpressionSyntax || node is AttributeSyntax || node is ConstructorInitializerSyntax)
        {
            var info = ctx.Model.GetSymbolInfo(node);
            Add(info.Symbol, reason);
            if (info.Symbol == null && info.CandidateSymbols.Length > 0)
            {
                foreach (var candidate in info.CandidateSymbols) Add(candidate, reason);
                if (info.CandidateReason != CandidateReason.MemberGroup) At(ctx, node, "参照候補を全て保持: " + info.CandidateReason);
            }
            if (info.Symbol is IMethodSymbol method && method.ContainingType != null && (method.ContainingType.TypeKind == TypeKind.Interface || method.IsVirtual || method.IsAbstract || method.IsOverride))
                Dispatch(method, reason);
            if (info.Symbol is IPropertySymbol prop && (prop.ContainingType.TypeKind == TypeKind.Interface || prop.IsVirtual || prop.IsAbstract || prop.IsOverride))
                Dispatch(prop, reason);
        }
        if (node is BinaryExpressionSyntax || node is PrefixUnaryExpressionSyntax || node is PostfixUnaryExpressionSyntax || node is AssignmentExpressionSyntax || node is CastExpressionSyntax)
        {
            var op = ctx.Model.GetOperation(node);
            if (op is IBinaryOperation binary) Add(binary.OperatorMethod, reason);
            if (op is IUnaryOperation unary) Add(unary.OperatorMethod, reason);
            if (op is IConversionOperation conversion) Add(conversion.OperatorMethod, reason);
            if (op is ICompoundAssignmentOperation compound) Add(compound.OperatorMethod, reason);
            if (op is IIncrementOrDecrementOperation increment) Add(increment.OperatorMethod, reason);
        }
        if (node is ForEachStatementSyntax each)
        {
            var info = ctx.Model.GetForEachStatementInfo(each);
            Add(info.GetEnumeratorMethod, reason); Add(info.MoveNextMethod, reason); Add(info.CurrentProperty, reason); Add(info.DisposeMethod, reason);
        }
        if (node is AwaitExpressionSyntax awaitExpression)
        {
            var info = ctx.Model.GetAwaitExpressionInfo(awaitExpression);
            Add(info.GetAwaiterMethod, reason); Add(info.GetResultMethod, reason); Add(info.IsCompletedProperty, reason);
        }
        if (node is AssignmentExpressionSyntax assignment && assignment.Left is MemberAccessExpressionSyntax left)
        {
            if (left.Name.Identifier.ValueText == "DataSource") PreserveData(ctx.Model.GetTypeInfo(assignment.Right).Type, BindingSelection, "DataSourceの画面バインド");
            if (left.Name.Identifier.ValueText == "MasterPageFile")
            {
                var value = ctx.Model.GetConstantValue(assignment.Right);
                if (value.HasValue && value.Value is string master) VisitMarkup(MarkupFile.Resolve(_report.PagePath, _webRoot, master), 2);
                else if (!hasManual && !_bindings.PageFiles.Keys.Any(k => k.Equals(_report.Page, StringComparison.OrdinalIgnoreCase))) At(ctx, assignment, "動的マスターの候補をPageFilesで指定してください。");
            }
        }
        if (node is InvocationExpressionSyntax call) ScanCall(call, ctx, owner, hasManual);
        if (node is ObjectCreationExpressionSyntax serializerCreation && ctx.Model.GetSymbolInfo(serializerCreation).Symbol is IMethodSymbol serializerConstructor &&
            new[] { "XmlSerializer", "DataContractSerializer", "DataContractJsonSerializer" }.Contains(serializerConstructor.ContainingType.Name))
            foreach (var argument in serializerCreation.ArgumentList?.Arguments.AsEnumerable() ?? Enumerable.Empty<ArgumentSyntax>())
                foreach (var type in ReflectedTypes(argument.Expression, ctx)) PreserveData(type, null, "シリアライザーの対象型");
        if (node is UsingStatementSyntax use)
        {
            ITypeSymbol? disposable = use.Expression != null ? ctx.Model.GetTypeInfo(use.Expression).Type : use.Declaration != null ? ctx.Model.GetTypeInfo(use.Declaration.Type).Type : null;
            if (disposable is INamedTypeSymbol dt)
                foreach (var candidate in _catalog.Candidates(dt)) foreach (var dispose in candidate.GetMembers("Dispose")) Add(dispose, "usingによるDispose");
        }
    }

    private void Dispatch(ISymbol symbol, string reason)
    {
        var type = symbol.ContainingType;
        foreach (var candidate in _catalog.Candidates(type))
        {
            if (type.TypeKind == TypeKind.Interface)
            {
                var localInterface = candidate.AllInterfaces.FirstOrDefault(i => SourceCatalog.Key(i) == SourceCatalog.Key(type));
                var localMember = localInterface?.GetMembers(symbol.Name).FirstOrDefault(m => SourceCatalog.Key(m) == SourceCatalog.Key(symbol));
                Add(localMember == null ? null : candidate.FindImplementationForInterfaceMember(localMember), "実装候補: " + reason);
            }
            else foreach (var member in candidate.GetMembers(symbol.Name))
            {
                ISymbol? current = member;
                while (current != null)
                {
                    if (SourceCatalog.Key(current) == SourceCatalog.Key(symbol)) { Add(member, "仮想呼び出し候補: " + reason); break; }
                    current = current is IMethodSymbol m ? m.OverriddenMethod : current is IPropertySymbol p ? p.OverriddenProperty : null;
                }
            }
        }
    }

    private void ScanCall(InvocationExpressionSyntax call, SourceContext ctx, SourceMember owner, bool hasManual)
    {
        var ma = call.Expression as MemberAccessExpressionSyntax;
        string name = ma?.Name.Identifier.ValueText ?? (call.Expression as IdentifierNameSyntax)?.Identifier.ValueText ?? "";
        var method = ctx.Model.GetSymbolInfo(call).Symbol as IMethodSymbol;
        string containing = method?.ContainingType?.ToDisplayString() ?? "";
        if (new[] { "GetService", "GetRequiredService", "Resolve", "GetInstance" }.Contains(name) && method != null)
        {
            var requested = method.TypeArguments.OfType<INamedTypeSymbol>().Concat(call.ArgumentList.Arguments.SelectMany(a => ReflectedTypes(a.Expression, ctx))).ToArray();
            foreach (var t in requested)
            {
                var candidates = _catalog.Candidates(t).ToArray();
                foreach (var implementation in candidates) Construct(implementation, "DI解決: " + owner.Display);
                if (candidates.Length == 0 && _catalog.Find(t) != null && !hasManual) At(ctx, call, "DIの実装型をTypeMappingsで指定してください: " + t);
            }
            if (requested.Length == 0 && _catalog.Find(method) == null && !hasManual) At(ctx, call, "DIの要求型・実装型をMembersで指定してください。");
        }
        if (name == "Serialize" || name == "SerializeObject" || name == "WriteObject" || name == "WriteObjectContent")
            if (containing.IndexOf("Serializ", StringComparison.OrdinalIgnoreCase) >= 0 || containing.IndexOf("Json", StringComparison.OrdinalIgnoreCase) >= 0)
                foreach (var argument in call.ArgumentList.Arguments) PreserveData(ctx.Model.GetTypeInfo(argument.Expression).Type, null, "シリアライズされるDTO");
        if (name.StartsWith("Deserialize", StringComparison.Ordinal) || name == "ReadObject")
            if (containing.IndexOf("Serializ", StringComparison.OrdinalIgnoreCase) >= 0 || containing.IndexOf("Json", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                PreserveData(ctx.Model.GetTypeInfo(call).Type, null, "デシリアライズされるDTO");
                if (method != null) foreach (var type in method.TypeArguments) PreserveData(type, null, "デシリアライズされるDTO");
            }
        if (containing == "System.Activator" && name == "CreateInstance")
        {
            var types = method!.TypeArguments.OfType<INamedTypeSymbol>().Concat(call.ArgumentList.Arguments.SelectMany(a => ReflectedTypes(a.Expression, ctx))).ToArray();
            foreach (var type in types) Construct(type, "リフレクションによる生成");
            if (types.Length == 0 && !hasManual) At(ctx, call, "Activatorの生成型をMembersで指定してください。");
        }
        if (ma != null && new[] { "GetMethod", "GetProperty", "GetField", "GetEvent", "GetMember", "GetMethods", "GetProperties", "GetFields", "GetMembers", "GetConstructor", "GetConstructors" }.Contains(name) &&
            (containing == "System.Type" || ctx.Model.GetTypeInfo(ma.Expression).Type?.ToDisplayString() == "System.Type"))
        {
            var types = ReflectedTypes(ma.Expression, ctx).ToArray();
            string? memberName = call.ArgumentList.Arguments.Count > 0 && ctx.Model.GetConstantValue(call.ArgumentList.Arguments[0].Expression).Value is string value ? value : null;
            bool all = name.EndsWith("s", StringComparison.Ordinal) || name.StartsWith("GetConstructor", StringComparison.Ordinal);
            foreach (var type in types)
            {
                if (name.StartsWith("GetConstructor", StringComparison.Ordinal)) Construct(type, "リフレクションのコンストラクタ");
                else foreach (var member in new[] { type }.Concat(SourceCatalog.Bases(type)).SelectMany(t => all ? t.GetMembers().AsEnumerable() : memberName == null ? Array.Empty<ISymbol>() : t.GetMembers(memberName).AsEnumerable()))
                    Add(member, "リフレクション: " + owner.Display);
            }
            if ((types.Length == 0 || (!all && memberName == null)) && !hasManual) At(ctx, call, "リフレクションの参照先をMembersで指定してください。");
        }
        if (ctx.Model.GetOperation(call) is IDynamicInvocationOperation)
        {
            bool found = false;
            if (ma != null)
                foreach (var type in RuntimeTypes(ma.Expression, ctx, new HashSet<ISymbol>(SymbolEqualityComparer.Default)))
                    foreach (var member in type.GetMembers(name)) { Add(member, "dynamic呼び出し: " + owner.Display); found = true; }
            if (!found && !hasManual) At(ctx, call, "dynamicの参照先をMembersで指定してください。");
        }
        // Non-generic collection construction and serializer constructors are also dependencies.
    }

    private IEnumerable<INamedTypeSymbol> ReflectedTypes(ExpressionSyntax expression, SourceContext ctx)
    {
        if (expression is TypeOfExpressionSyntax tof && ctx.Model.GetTypeInfo(tof.Type).Type is INamedTypeSymbol type) return new[] { type };
        if (expression is InvocationExpressionSyntax call && call.Expression is MemberAccessExpressionSyntax ma)
        {
            if (ma.Name.Identifier.ValueText == "GetType" && call.ArgumentList.Arguments.Count == 0) return RuntimeTypes(ma.Expression, ctx, new HashSet<ISymbol>(SymbolEqualityComparer.Default));
            if (ma.Name.Identifier.ValueText == "GetType" && call.ArgumentList.Arguments.Count > 0 && ctx.Model.GetConstantValue(call.ArgumentList.Arguments[0].Expression).Value is string name) return _catalog.FindTypes(name);
        }
        var local = ctx.Model.GetSymbolInfo(expression).Symbol as ILocalSymbol;
        if (local?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax variable && variable.Initializer != null && variable.Initializer.Value.Span != expression.Span)
            return ReflectedTypes(variable.Initializer.Value, ctx);
        return Array.Empty<INamedTypeSymbol>();
    }

    private IEnumerable<INamedTypeSymbol> RuntimeTypes(ExpressionSyntax expression, SourceContext ctx, HashSet<ISymbol> visited)
    {
        var symbol = ctx.Model.GetSymbolInfo(expression).Symbol;
        if (symbol != null && !visited.Add(symbol)) return Array.Empty<INamedTypeSymbol>();
        var result = new List<INamedTypeSymbol>();
        var type = ctx.Model.GetTypeInfo(expression).Type as INamedTypeSymbol;
        if (type != null && type.TypeKind != TypeKind.Dynamic) result.AddRange(type.TypeKind == TypeKind.Interface ? _catalog.Candidates(type) : new[] { type });
        if (symbol != null)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                var context = _catalog.ContextFor(reference.SyntaxTree) ?? ctx;
                if (reference.GetSyntax() is VariableDeclaratorSyntax variable && variable.Initializer != null) result.AddRange(RuntimeTypes(variable.Initializer.Value, context, visited));
            }
            var body = expression.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
            if (body != null)
                foreach (var assignment in body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => SymbolEqualityComparer.Default.Equals(ctx.Model.GetSymbolInfo(a.Left).Symbol, symbol)))
                    result.AddRange(RuntimeTypes(assignment.Right, ctx, visited));
        }
        return result.GroupBy(SourceCatalog.Key).Select(g => g.First()).ToArray();
    }

    private void PreserveData(ITypeSymbol? type, HashSet<string>? names, string reason)
    {
        if (type is IArrayTypeSymbol array) { PreserveData(array.ElementType, names, reason); return; }
        if (type is not INamedTypeSymbol named) return;
        string visitKey = SourceCatalog.Key(named) + ":" + (names == null ? "*" : string.Join(",", names.OrderBy(n => n)));
        if (!_preserved.Add(visitKey)) return;
        foreach (var arg in named.TypeArguments) PreserveData(arg, names, reason);
        if (_catalog.Find(named) == null) return;
        Add(named, reason);
        foreach (var member in named.GetMembers().Concat(SourceCatalog.Bases(named).Where(t => _catalog.Find(t) != null).SelectMany(t => t.GetMembers())))
        {
            if (member.IsStatic || (member is not IPropertySymbol && member is not IFieldSymbol)) continue;
            if (names != null && !names.Any(n => n.Split('.')[0] == member.Name)) continue;
            if (names == null && member.DeclaredAccessibility != Accessibility.Public && !member.GetAttributes().Any(a => new[] { "DataMemberAttribute", "JsonPropertyAttribute", "JsonIncludeAttribute" }.Contains(a.AttributeClass?.Name))) continue;
            Add(member, reason);
            var childNames = names == null ? null : new HashSet<string>(names.Where(n => n.StartsWith(member.Name + ".", StringComparison.Ordinal)).Select(n => n.Substring(member.Name.Length + 1)));
            if (childNames == null || childNames.Count > 0) PreserveData(member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type, childNames, reason);
        }
    }
}
