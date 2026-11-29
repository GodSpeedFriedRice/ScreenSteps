using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using ScreenSteps;

internal static class TestProgram
{
    private static int _checks;
    private static void Check(bool pass, string description)
    {
        if (!pass) throw new Exception("FAIL: " + description);
        Console.WriteLine("PASS: " + description); _checks++;
    }
    public static int Main(string[] args)
    {
        try
        {
            MSBuildLocator.RegisterInstance(MSBuildLocator.QueryVisualStudioInstances().OrderByDescending(i => i.Version).First());
            Run(Path.GetFullPath(args.Length == 0 ? "." : args[0])).GetAwaiter().GetResult();
            Console.WriteLine("検証成功: " + _checks); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task Run(string root)
    {
        string demo = Path.Combine(root, "samples", "Demo");
        string page = Path.Combine(demo, "Web", "Search.aspx");
        var o = Options.Parse(new[] { "--solution", Path.Combine(demo, "Demo.sln"), "--page", page, "--out", Path.Combine(root, "artifacts", "tests") });
        var bindings = new BindingsConfig();
        using (var catalog = await SourceCatalog.Load(o, bindings))
        {
            var report = new ScreenAnalyzer(catalog, o, bindings).Analyze(page);
            string cs = string.Join("\n", report.Files.Where(f => f.Kind == "C#").Select(f => f.Text));
            Check(!report.Failed && report.Issues.Count == 0, "代表画面が確認事項なしで解析できる: " + string.Join(" / ", report.Issues));
            Check(cs.Contains("検索メソッドの説明も抽出結果に残す") && cs.Contains("<summary>"), "参照するメソッドのsummaryを保持");
            Check(!cs.Contains("未使用メソッドの説明") && !cs.Contains("Unused") && !cs.Contains("NeverWiredHandler"), "未使用メソッド・プロパティ・コメントを除外");
            Check(cs.Contains("Normalize(string value)") && cs.Contains("Initializer.Start()"), "間接呼び出しとフィールド初期化を保持");
            Check(cs.Contains("partial void CustomHook()") && cs.Contains("AppCommon.Hook()"), "除外した生成コードからの手書き呼び出しも追跡");
            Check(cs.Contains("string Apply()") && cs.Contains("string Run()") && cs.Contains("string Execute()"), "DI・リフレクション・dynamicの実装へ到達");
            Check(cs.Contains("implicit operator string") && cs.Contains("string Label"), "暗黙のユーザー定義変換とdynamicプロパティを追跡");
            Check(!cs.Contains("InactiveMethod"), "現在のビルド構成で無効なコードを除外");
            Check(cs.Contains("string Address") && !cs.Contains("UnusedSecret"), "シリアライズ用DTOと名前指定バインドを区別");
            Check(!report.Files.Any(f => f.Path.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase) || f.Kind == "CSS" || f.Path.Contains("Global.asax")), "既定で生成コード・CSS・Globalを除外");
            Check(!cs.Contains("AppCommon.Start()"), "アプリ共通の開始処理は既定で含めない");
            Check(report.Files[0].Path.EndsWith("Search.aspx") && report.Files[1].Path.EndsWith("Search.aspx.cs") && report.Files[2].Path.EndsWith("Site.master"), "画面・コードビハインド・マスターの順で出力");
            Check(report.PhysicalLines > report.CodeLines, "コメント・空行込みと除外の両方を集計");
            foreach (var file in report.Files.Where(f => f.Kind == "C#"))
            {
                Check(!CSharpSyntaxTree.ParseText(file.Text).GetDiagnostics().Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error), "抽出C#の構文を維持: " + Path.GetFileName(file.Path));
                Check(file.PhysicalLines.Count == SourceText.From(file.Text).Lines.Count(l => l.SpanIncludingLineBreak.Length > 0), "出力C#と元ソースの保持行数が一致: " + Path.GetFileName(file.Path));
            }
            var other = new ScreenAnalyzer(catalog, o, bindings).Analyze(Path.Combine(demo, "Web", "Other.aspx"));
            Check(!other.Failed && !other.Files.Where(f => f.Kind == "C#").Any(f => f.Text.Contains("string Save()")), "画面別に依存集合を分離");
            ReportWriter.Write(new System.Collections.Generic.List<ScreenReport> { report, other }, o, catalog.Root);
            string csv = File.ReadAllText(Path.Combine(o.Output, "summary.csv"));
            Check(csv.Contains("空行コメント込み行数") && csv.Contains("空行コメント除外行数") && csv.Contains("[重複除外合計]"), "CSVに両行数と共有コードの重複除外合計を出力");
            Check(File.ReadAllText(Path.Combine(o.Output, report.OutputPath)).Contains("<summary>"), "画面別TXTにsummaryを出力");
            var unknown = new ScreenAnalyzer(catalog, o, bindings).Analyze(Path.Combine(demo, "Web", "Unknown.aspx"));
            Check(!unknown.Failed && unknown.Issues.Any(i => i.Contains("リフレクション")), "実行時に決まる参照を確認事項に表示");
            var configured = BindingsConfig.Read(Path.Combine(demo, "bindings.json"));
            var fixedReport = new ScreenAnalyzer(catalog, o, configured).Analyze(Path.Combine(demo, "Web", "Unknown.aspx"));
            Check(fixedReport.Issues.Count == 0 && fixedReport.Files.Any(f => f.Text.Contains("string Run()")), "Members設定で動的参照を補完");
            o.IncludeGenerated = true; o.IncludeAppCommon = true; o.IncludeCss = true;
            var all = new ScreenAnalyzer(catalog, o, bindings).Analyze(page);
            Check(!all.Failed && all.Files.Any(f => f.Path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)), "引数で生成コードを追加");
            Check(all.Files.Any(f => f.Path.EndsWith("Global.asax.cs")) && all.Files.Any(f => f.Text.Contains("AppCommon.Start()")), "引数でアプリ共通コードを追加");
            Check(all.Files.Count(f => f.Kind == "CSS") == 2, "CSSとimport先を追加");
            o.Excludes.Add("**/Services.cs");
            var excluded = new ScreenAnalyzer(catalog, o, bindings).Analyze(page);
            Check(!excluded.Files.Any(f => f.Path.EndsWith("Services.cs")) && excluded.Files.Any(f => f.Path.EndsWith("GeneratedData.cs")), "任意パターン除外でも依存解析は継続");
            var inline = new ScreenAnalyzer(catalog, o, bindings).Analyze(Path.Combine(demo, "Web", "Inline.aspx"));
            Check(!inline.Failed && inline.Issues.Count == 0, "ASPX内サーバーコードを解析: " + string.Join(" / ", inline.Issues));
        }
        var directoryOptions = Options.Parse(new[] { "--solution", Path.Combine(demo, "Demo.sln"), "--directory", Path.Combine(demo, "Web"), "--recursive", "--line-mode", "physical" });
        Check(directoryOptions.Pages.Count == 4 && directoryOptions.LineMode == "physical", "フォルダ指定・再帰探索・物理行数モード");
        var multiple = Options.Parse(new[] { "--solution", Path.Combine(demo, "Demo.sln"), "--page", page, "--page", page });
        Check(multiple.Pages.Count == 1, "重複した画面引数を除外");
    }
}
