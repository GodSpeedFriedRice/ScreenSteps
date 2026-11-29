using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ScreenSteps;

internal sealed class ScreenReport
{
    public string Page { get; set; } = "";
    public string PagePath { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public List<ExtractedFile> Files { get; set; } = new List<ExtractedFile>();
    public SortedSet<string> Issues { get; } = new SortedSet<string>(StringComparer.Ordinal);
    public Dictionary<string, string> Reasons { get; } = new Dictionary<string, string>();
    public Dictionary<string, int> FileRanks { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public bool Failed { get; set; }
    public string Status => Failed ? "失敗" : Issues.Count == 0 ? "完了" : "要確認";
    public int CodeLines => Files.Sum(f => f.CodeLines.Count);
    public int PhysicalLines => Files.Sum(f => f.PhysicalLines.Count);
    public int SelectedLines(Options o) => o.LineMode == "physical" ? PhysicalLines : CodeLines;
}

internal sealed class ExtractedFile
{
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Rank { get; set; }
    public string Text { get; set; } = "";
    public HashSet<int> PhysicalLines { get; } = new HashSet<int>();
    public HashSet<int> CodeLines { get; } = new HashSet<int>();
    public HashSet<int> CSharpLines { get; } = new HashSet<int>();
    public HashSet<int> CSharpPhysicalLines { get; } = new HashSet<int>();
    public List<string> Reasons { get; } = new List<string>();

    public static ExtractedFile CSharp(SourceContext ctx, IEnumerable<SyntaxNode> selected, int rank)
    {
        var root = ctx.Tree.GetRoot();
        var selectedSpans = new HashSet<TextSpan>(selected.Select(n => n.Span));
        bool Keep(SyntaxNode n) => selectedSpans.Contains(n.Span) || n.DescendantNodes().Any(d => selectedSpans.Contains(d.Span));
        var remove = new List<SyntaxNode>();
        void Walk(SyntaxNode n)
        {
            foreach (var child in n.ChildNodes())
            {
                if (child is MemberDeclarationSyntax member && member is not BaseNamespaceDeclarationSyntax)
                {
                    bool keep = Keep(member);
                    if (member is BaseFieldDeclarationSyntax field) keep = field.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(v => selectedSpans.Contains(v.Span));
                    if (!keep) { remove.Add(member); continue; }
                    if (member is TypeDeclarationSyntax) Walk(member);
                }
                else if (child is BaseNamespaceDeclarationSyntax) Walk(child);
            }
        }
        Walk(root);
        var spans = remove.Select(n => n.FullSpan).Concat(root.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)).Select(t => t.Span)).OrderBy(s => s.Start).ToArray();
        var filtered = root.RemoveNodes(remove, SyntaxRemoveOptions.KeepUnbalancedDirectives) ?? root;
        filtered = filtered.ReplaceTrivia(filtered.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)), (_, __) => default);
        var file = new ExtractedFile { Path = ctx.Path, Kind = "C#", Rank = rank, Text = filtered.ToFullString() };
        var source = ctx.Tree.GetText();
        int position = 0;
        foreach (var span in spans)
        {
            if (span.Start > position) AddLines(source, TextSpan.FromBounds(position, span.Start), file.PhysicalLines);
            position = Math.Max(position, span.End);
        }
        if (position < source.Length) AddLines(source, TextSpan.FromBounds(position, source.Length), file.PhysicalLines);
        bool Removed(TextSpan span) => spans.Any(s => s.Contains(span));
        foreach (var token in root.DescendantTokens())
            if (!Removed(token.Span) && token.Span.Length > 0) AddLines(source, token.Span, file.CodeLines);
        foreach (var trivia in root.DescendantTrivia().Where(t => t.IsDirective && !Removed(t.Span))) AddLines(source, trivia.Span, file.CodeLines);
        file.CSharpLines.UnionWith(file.CodeLines);
        file.CSharpPhysicalLines.UnionWith(file.PhysicalLines);
        return file;
    }

    public static ExtractedFile Markup(MarkupFile markup, int rank)
    {
        var file = Plain(markup.Path, markup.Text, "ASPX等", rank);
        string masked = Regex.Replace(markup.Text, @"<%--.*?--%>|<!--.*?-->", m => Mask(m.Value), RegexOptions.Singleline);
        var chars = masked.ToCharArray();
        foreach (var region in markup.Code)
        {
            string code = markup.Text.Substring(region.Span.Start, region.Span.Length);
            var tokens = SyntaxFactory.ParseTokens(code).ToArray();
            foreach (var trivia in tokens.SelectMany(t => t.LeadingTrivia.Concat(t.TrailingTrivia)).Where(IsComment))
                for (int i = trivia.Span.Start; i < trivia.Span.End; i++)
                    if (chars[region.Span.Start + i] != '\r' && chars[region.Span.Start + i] != '\n') chars[region.Span.Start + i] = ' ';
            var source = SourceText.From(markup.Text);
            AddLines(source, region.Span, file.CSharpPhysicalLines);
            foreach (var token in tokens.Where(t => t.Span.Length > 0))
                AddLines(source, new TextSpan(region.Span.Start + token.Span.Start, token.Span.Length), file.CSharpLines);
        }
        // Inline style/script comments are excluded without following external assets.
        foreach (Match script in Regex.Matches(new string(chars), @"<(?:script|style)\b[^>]*>(?<body>.*?)</(?:script|style)\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var body = script.Groups["body"];
            string stripped = StripCStyleComments(body.Value);
            for (int i = 0; i < stripped.Length; i++) chars[body.Index + i] = stripped[i];
        }
        file.CodeLines.Clear(); AddNonBlankLines(new string(chars), file.CodeLines);
        file.CSharpLines.IntersectWith(file.CodeLines);
        return file;
    }

    public static ExtractedFile Plain(string path, string text, string kind, int rank)
    {
        var file = new ExtractedFile { Path = path, Text = text, Kind = kind, Rank = rank };
        var source = SourceText.From(text);
        foreach (var line in source.Lines) if (line.SpanIncludingLineBreak.Length > 0) file.PhysicalLines.Add(line.LineNumber);
        AddNonBlankLines(kind == "CSS" ? StripCStyleComments(text) : text, file.CodeLines);
        return file;
    }
    private static bool IsComment(SyntaxTrivia t) => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) || t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);
    private static string Mask(string text) => new string(text.Select(c => c == '\n' || c == '\r' ? c : ' ').ToArray());
    private static string StripCStyleComments(string text)
    {
        return Regex.Replace(text, @"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|`(?:\\.|[^`\\])*`|(?<comment>/\*.*?\*/|//[^\r\n]*)", m => m.Groups["comment"].Success ? Mask(m.Value) : m.Value, RegexOptions.Singleline);
    }
    private static void AddNonBlankLines(string text, HashSet<int> lines)
    {
        foreach (var line in SourceText.From(text).Lines) if (!string.IsNullOrWhiteSpace(line.ToString())) lines.Add(line.LineNumber);
    }
    internal static void AddLines(SourceText source, TextSpan span, HashSet<int> lines)
    {
        if (span.Length == 0) return;
        int first = source.Lines.GetLineFromPosition(span.Start).LineNumber;
        int last = source.Lines.GetLineFromPosition(Math.Min(span.End - 1, source.Length)).LineNumber;
        for (int i = first; i <= last; i++)
        {
            var line = source.Lines[i];
            if (line.SpanIncludingLineBreak.Length > 0 && (line.Span.Length == 0 || span.OverlapsWith(line.Span))) lines.Add(i);
        }
    }
}

internal static class ReportWriter
{
    private static readonly Encoding Utf8Bom = new UTF8Encoding(true);
    public static void Write(List<ScreenReport> reports, Options options, string root)
    {
        Directory.CreateDirectory(options.Output);
        var csv = new StringBuilder();
        Row(csv, "画面", "行数", "空行コメント込み行数", "空行コメント除外行数", "ASPX等行数", "C#行数", "CSS行数", "ファイル数", "状態", "確認事項", "出力テキスト", "行数設定", "構成", "プラットフォーム");
        foreach (var report in reports)
        {
            string relative = report.Page;
            if (System.IO.Path.IsPathRooted(relative) || relative.Split('/').Contains(".."))
            {
                using (var sha = SHA256.Create()) relative = "outside/" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(report.PagePath))).Replace("-", "").Substring(0, 12) + "/" + System.IO.Path.GetFileName(report.PagePath);
            }
            report.OutputPath = "screens/" + relative.Replace('\\', '/') + ".txt";
            string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(options.Output, report.OutputPath));
            if (!path.StartsWith(options.Output.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("出力先が範囲外です。");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var text = new StringBuilder();
            text.AppendLine("画面: " + report.Page);
            text.AppendLine("状態: " + report.Status);
            text.AppendLine("解析構成: " + options.Configuration + " / " + options.Platform);
            text.AppendLine("行数設定: " + options.LineMode + " / 設定値=" + report.SelectedLines(options) + " / 空行コメント込み=" + report.PhysicalLines + " / 空行コメント除外=" + report.CodeLines);
            text.AppendLine("コメント・<summary>は保持。行数は元ファイルの行位置で重複排除。以下の見出しは行数対象外。");
            text.AppendLine("外部DLL・除外した生成コードは既存参照を前提にしています。実行・ビルドによる動作保証は行いません。");
            foreach (var issue in report.Issues) text.AppendLine("確認事項: " + issue);
            foreach (var file in report.Files)
            {
                text.AppendLine(); text.AppendLine("================================================================================");
                text.AppendLine("FILE: " + Paths.Relative(root, file.Path));
                text.AppendLine("種類: " + file.Kind + " / 空行コメント込み=" + file.PhysicalLines.Count + " / 空行コメント除外=" + file.CodeLines.Count);
                foreach (var reason in file.Reasons) text.AppendLine("参照: " + reason);
                text.AppendLine("--------------------------------------------------------------------------------");
                text.Append(file.Text); if (!file.Text.EndsWith("\n", StringComparison.Ordinal)) text.AppendLine();
            }
            File.WriteAllText(path, text.ToString(), Utf8Bom);
            bool physical = options.LineMode == "physical";
            int cs = report.Files.Sum(f => physical ? f.CSharpPhysicalLines.Count : f.CSharpLines.Count);
            int markup = report.Files.Where(f => f.Kind == "ASPX等").Sum(f => physical ? f.PhysicalLines.Count - f.CSharpPhysicalLines.Count : f.CodeLines.Count - f.CSharpLines.Count);
            Row(csv, report.Page, report.Failed ? "" : report.SelectedLines(options).ToString(), report.PhysicalLines, report.CodeLines, markup, cs,
                report.Files.Where(f => f.Kind == "CSS").Sum(f => physical ? f.PhysicalLines.Count : f.CodeLines.Count), report.Files.Count, report.Status,
                string.Join(" | ", report.Issues), report.OutputPath, options.LineMode, options.Configuration, options.Platform);
        }
        // Totals distinguish screen-attributed volume from unique source volume.
        var successful = reports.Where(r => !r.Failed).ToArray();
        Row(csv, "[画面別合計]", successful.Sum(r => r.SelectedLines(options)), successful.Sum(r => r.PhysicalLines), successful.Sum(r => r.CodeLines), "", "", "", "", successful.Length == reports.Count ? "集計" : "部分集計", "", "", options.LineMode, options.Configuration, options.Platform);
        int uniquePhysical = UniqueLines(successful, true), uniqueCode = UniqueLines(successful, false);
        Row(csv, "[重複除外合計]", options.LineMode == "physical" ? uniquePhysical : uniqueCode, uniquePhysical, uniqueCode, "", "", "", "", successful.Length == reports.Count ? "集計" : "部分集計", "", "", options.LineMode, options.Configuration, options.Platform);
        File.WriteAllText(System.IO.Path.Combine(options.Output, "summary.csv"), csv.ToString(), Utf8Bom);
    }
    private static int UniqueLines(IEnumerable<ScreenReport> reports, bool physical) => reports.SelectMany(r => r.Files)
        .GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Sum(g => g.SelectMany(f => physical ? f.PhysicalLines : f.CodeLines).Distinct().Count());
    private static void Row(StringBuilder b, params object[] values) => b.AppendLine(string.Join(",", values.Select(v => "\"" + Convert.ToString(v)?.Replace("\"", "\"\"") + "\"")));
}
