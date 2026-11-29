using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace ScreenSteps;

internal sealed class SourceContext
{
    public CSharpCompilation Compilation { get; set; } = null!;
    public SyntaxTree Tree { get; set; } = null!;
    public SemanticModel Model { get; set; } = null!;
    public bool Synthetic { get; set; }
    public string? MarkupPath { get; set; }
    public string Path => Tree.FilePath;
}

internal sealed class SourceMember
{
    public ISymbol Symbol { get; set; } = null!;
    public List<Tuple<SyntaxNode, SourceContext>> Declarations { get; } = new List<Tuple<SyntaxNode, SourceContext>>();
    public string Key => SourceCatalog.Key(Symbol);
    public string Display => Symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
}

internal sealed class SourceCatalog : IDisposable
{
    private MSBuildWorkspace _workspace = null!;
    public string Root { get; private set; } = "";
    public List<SourceContext> Contexts { get; } = new List<SourceContext>();
    public Dictionary<string, SourceMember> Members { get; } = new Dictionary<string, SourceMember>(StringComparer.Ordinal);
    public List<INamedTypeSymbol> Types { get; } = new List<INamedTypeSymbol>();
    public Dictionary<string, MarkupFile> Markup { get; } = new Dictionary<string, MarkupFile>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<INamedTypeSymbol>> Implementations { get; } = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
    public ConcurrentBag<string> LoadIssues { get; } = new ConcurrentBag<string>();
    private readonly Dictionary<SyntaxTree, string> _synthetics = new Dictionary<SyntaxTree, string>();

    public static ISymbol Normalize(ISymbol symbol)
    {
        if (symbol is IMethodSymbol method)
        {
            if (method.AssociatedSymbol != null) return Normalize(method.AssociatedSymbol);
            return (method.ReducedFrom ?? method).OriginalDefinition;
        }
        return symbol.OriginalDefinition;
    }
    public static string Key(ISymbol symbol)
    {
        var s = Normalize(symbol);
        return (s.ContainingAssembly?.Name ?? "") + "|" + (s.GetDocumentationCommentId() ?? s.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
    }
    public SourceMember? Find(ISymbol? symbol)
    {
        if (symbol == null) return null;
        Members.TryGetValue(Key(symbol), out var member);
        return member;
    }
    public IEnumerable<INamedTypeSymbol> FindTypes(string name)
    {
        name = name.Split(',')[0].Trim().Replace("global::", "");
        return Types.Where(t => t.ToDisplayString() == name || t.MetadataName == name || t.GetDocumentationCommentId() == name || t.ToDisplayString().Replace('.', '+') == name);
    }
    public IEnumerable<SourceMember> FindReferences(string id) => Members.Values.Where(m => m.Symbol.GetDocumentationCommentId() == id || m.Display == id);
    public SourceContext? ContextFor(SyntaxTree tree) => Contexts.FirstOrDefault(c => c.Tree == tree);

    public static async Task<SourceCatalog> Load(Options options, BindingsConfig bindings)
    {
        var c = new SourceCatalog { Root = Path.GetDirectoryName(options.Solution)! };
        c._workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["Configuration"] = options.Configuration, ["Platform"] = options.Platform
        });
        c._workspace.LoadMetadataForReferencedProjects = false;
        c._workspace.RegisterWorkspaceFailedHandler(e => c.LoadIssues.Add("プロジェクト読込: " + e.Diagnostic.Message));
        Console.WriteLine("ソリューションを読み込んでいます...");
        var solution = await c._workspace.OpenSolutionAsync(options.Solution);
        foreach (var mapping in bindings.AssemblySources)
        {
            string path = Path.GetFullPath(Path.Combine(options.Bindings == null ? c.Root : Path.GetDirectoryName(options.Bindings)!, mapping.Value));
            var sourceProject = c._workspace.CurrentSolution.Projects.FirstOrDefault(p => string.Equals(p.FilePath, path, StringComparison.OrdinalIgnoreCase)) ?? await c._workspace.OpenProjectAsync(path);
            if (!string.Equals(sourceProject.AssemblyName, mapping.Key, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("AssemblySourcesの名前とプロジェクトのAssemblyNameが一致しません: " + mapping.Key + " / " + sourceProject.AssemblyName);
        }
        solution = c._workspace.CurrentSolution;
        if (!solution.Projects.Any(p => p.Language == LanguageNames.CSharp))
            throw new InvalidOperationException("C#プロジェクトを読み込めません。csprojのないWeb Site形式はこの版では対象外です。");
        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            var compilation = await project.GetCompilationAsync() as CSharpCompilation;
            if (compilation == null) { c.LoadIssues.Add("コンパイル情報を取得できません: " + project.Name); continue; }
            foreach (var tree in compilation.SyntaxTrees.ToArray())
            {
                if (!File.Exists(tree.FilePath)) continue;
                string original = TextFiles.Read(tree.FilePath, options.Encoding);
                if (!string.Equals(original, tree.GetText().ToString(), StringComparison.Ordinal))
                    compilation = compilation.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText(original, (CSharpParseOptions)tree.Options, tree.FilePath));
            }
            string dir = Path.GetDirectoryName(project.FilePath!)!;
            var markupPaths = Paths.EnumerateFiles(dir, true).Where(p => !Paths.IsBuildPath(p) &&
                new[] { ".aspx", ".ascx", ".master", ".asax" }.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var path in markupPaths)
            {
                if (!c.Markup.TryGetValue(path, out var markup)) { markup = MarkupFile.Read(path, dir, options); c.Markup[path] = markup; }
                if (markup.Code.Count > 0)
                {
                    var tree = c.CreateInlineTree(markup, compilation);
                    compilation = compilation.AddSyntaxTrees(tree);
                    c._synthetics[tree] = path;
                }
            }
            foreach (var tree in compilation.SyntaxTrees)
                c.Contexts.Add(new SourceContext
                {
                    Compilation = compilation, Tree = tree, Model = compilation.GetSemanticModel(tree),
                    Synthetic = c._synthetics.ContainsKey(tree), MarkupPath = c._synthetics.TryGetValue(tree, out var mp) ? mp : null
                });
        }
        c.BuildIndex();
        c.DiscoverRegistrations(bindings);
        return c;
    }

    private SyntaxTree CreateInlineTree(MarkupFile f, CSharpCompilation compilation)
    {
        string inherited = f.TypeName;
        bool merge = inherited.Length > 0 && compilation.GetTypeByMetadataName(inherited)?.Locations.Any(l => l.IsInSource) == true &&
            (f.Directive.ContainsKey("CodeBehind") || f.Directive.ContainsKey("CodeFile"));
        string fullName = merge ? inherited : "__ScreenSteps.Inline_" + Markup.Count;
        f.SyntheticType = fullName;
        int last = fullName.LastIndexOf('.');
        string ns = last < 0 ? "" : fullName.Substring(0, last);
        string name = last < 0 ? fullName : fullName.Substring(last + 1);
        var b = new System.Text.StringBuilder();
        b.AppendLine("using System; using System.Collections; using System.Collections.Generic; using System.Collections.Specialized; using System.Linq; using System.Text; using System.Web; using System.Web.UI; using System.Web.UI.WebControls; using System.Web.UI.HtmlControls;");
        foreach (var imported in f.Imports.Concat(TextFiles.ConfigElements(WebRoot(f.Path), Path.GetDirectoryName(f.Path)!, "namespaces").SelectMany(e => e.Elements("add")).Select(e => (string?)e.Attribute("namespace")).Where(n => !string.IsNullOrWhiteSpace(n))!).Distinct())
            b.Append("using ").Append(imported).AppendLine(";");
        if (ns.Length > 0) b.Append("namespace ").Append(ns).AppendLine(" {");
        b.Append("partial class ").Append(name);
        if (!merge) b.Append(" : global::").Append(inherited.Length == 0 ? "System.Web.UI.Page" : inherited);
        b.AppendLine(" {");
        foreach (var region in f.Code.Where(r => r.Script)) b.AppendLine(f.Text.Substring(region.Span.Start, region.Span.Length));
        b.AppendLine("void __ScreenStepsMarkup() {");
        int i = 0;
        foreach (var region in f.Code.Where(r => !r.Script).OrderBy(r => r.Span.Start))
        {
            string code = f.Text.Substring(region.Span.Start, region.Span.Length);
            if (region.Expression) b.Append("object __ss").Append(i++).Append(" = (object)(").Append(code).AppendLine(");");
            else b.AppendLine(code);
        }
        b.AppendLine("}"); b.AppendLine("}"); if (ns.Length > 0) b.AppendLine("}");
        return CSharpSyntaxTree.ParseText(b.ToString(), compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions,
            f.Path + ".screensteps.generated.cs");
    }

    private void BuildIndex()
    {
        foreach (var ctx in Contexts)
        foreach (var node in ctx.Tree.GetRoot().DescendantNodes().Where(n => n is BaseTypeDeclarationSyntax || n is DelegateDeclarationSyntax ||
            n is BaseMethodDeclarationSyntax || n is BasePropertyDeclarationSyntax || n is VariableDeclaratorSyntax || n is EnumMemberDeclarationSyntax))
        {
            var symbol = ctx.Model.GetDeclaredSymbol(node);
            if (symbol == null || symbol is ILocalSymbol || symbol is IParameterSymbol) continue;
            if (symbol is IFieldSymbol && node.Parent?.Parent is not BaseFieldDeclarationSyntax && node is not EnumMemberDeclarationSyntax) continue;
            string key = Key(symbol);
            if (!Members.TryGetValue(key, out var member)) Members[key] = member = new SourceMember { Symbol = symbol };
            member.Declarations.Add(Tuple.Create(node, ctx));
        }
        Types.AddRange(Members.Values.Select(m => m.Symbol).OfType<INamedTypeSymbol>());
    }

    private void DiscoverRegistrations(BindingsConfig bindings)
    {
        foreach (var pair in bindings.TypeMappings)
        {
            var services = FindTypes(pair.Key).ToArray();
            foreach (var service in services)
            foreach (var implementation in pair.Value.SelectMany(FindTypes)) Register(service, implementation);
            if (services.Length == 0) LoadIssues.Add("TypeMappingsの型が見つかりません: " + pair.Key);
            foreach (var implementation in pair.Value)
                if (!FindTypes(implementation).Any()) LoadIssues.Add("TypeMappingsの実装型が見つかりません: " + implementation);
        }
        var names = new HashSet<string>(new[] { "AddTransient", "AddScoped", "AddSingleton", "RegisterType", "Register", "To" });
        foreach (var ctx in Contexts)
        foreach (var call in ctx.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var generic = (call.Expression as MemberAccessExpressionSyntax)?.Name as GenericNameSyntax ?? call.Expression as GenericNameSyntax;
            if (generic == null || !names.Contains(generic.Identifier.ValueText)) continue;
            var args = generic.TypeArgumentList.Arguments.Select(a => ctx.Model.GetTypeInfo(a).Type as INamedTypeSymbol).ToArray();
            if (args.Length == 2 && args[0] != null && args[1] != null) Register(args[0]!, args[1]!);
            if (generic.Identifier.ValueText == "To" && args.Length == 1 && args[0] != null && call.Expression is MemberAccessExpressionSyntax ma && ma.Expression is InvocationExpressionSyntax bind)
            {
                var bound = (bind.Expression as MemberAccessExpressionSyntax)?.Name as GenericNameSyntax ?? bind.Expression as GenericNameSyntax;
                if (bound != null && bound.Identifier.ValueText == "Bind" && bound.TypeArgumentList.Arguments.Count == 1 &&
                    ctx.Model.GetTypeInfo(bound.TypeArgumentList.Arguments[0]).Type is INamedTypeSymbol service) Register(service, args[0]!);
            }
        }
    }
    private void Register(INamedTypeSymbol service, INamedTypeSymbol implementation)
    {
        string key = Key(service);
        if (!Implementations.TryGetValue(key, out var list)) Implementations[key] = list = new List<INamedTypeSymbol>();
        if (!list.Any(t => Key(t) == Key(implementation))) list.Add(implementation);
    }
    public IEnumerable<INamedTypeSymbol> Candidates(INamedTypeSymbol type)
    {
        if (Implementations.TryGetValue(Key(type), out var registered)) return registered;
        return Types.Where(t => !t.IsAbstract && t.TypeKind == TypeKind.Class &&
            (Key(t) == Key(type) || t.AllInterfaces.Any(i => Key(i) == Key(type)) || Bases(t).Any(b => Key(b) == Key(type))));
    }
    public static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol type)
    {
        for (var b = type.BaseType; b != null; b = b.BaseType) yield return b;
    }
    public string WebRoot(string page)
    {
        var owning = _workspace.CurrentSolution.Projects.Where(p => p.FilePath != null).Select(p => Path.GetDirectoryName(p.FilePath!)!)
            .Where(d => page.StartsWith(d.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).OrderByDescending(d => d.Length).FirstOrDefault();
        return owning ?? Root;
    }
    public void Dispose() => _workspace.Dispose();
}
