using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ScreenSteps;

internal sealed class Options
{
    public string Solution { get; set; } = "";
    public string Output { get; set; } = Path.GetFullPath("result");
    public string Configuration { get; set; } = "Debug";
    public string Platform { get; set; } = "AnyCPU";
    public string? MSBuild { get; set; }
    public string? Bindings { get; set; }
    public string Encoding { get; set; } = "auto";
    public string LineMode { get; set; } = "code";
    public bool Recursive { get; set; }
    public bool IncludeGenerated { get; set; }
    public bool IncludeAppCommon { get; set; }
    public bool IncludeCss { get; set; }
    public bool Help { get; set; }
    public List<string> Pages { get; } = new List<string>();
    public List<string> Directories { get; } = new List<string>();
    public List<string> Excludes { get; } = new List<string>();

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string Value()
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException(args[i - 1] + " に値が必要です。");
                return args[i];
            }
            switch (args[i])
            {
                case "--solution": o.Solution = Path.GetFullPath(Value()); break;
                case "--page": o.Pages.Add(Path.GetFullPath(Value())); break;
                case "--directory": o.Directories.Add(Path.GetFullPath(Value())); break;
                case "--out": o.Output = Path.GetFullPath(Value()); break;
                case "--recursive": o.Recursive = true; break;
                case "--include-generated": o.IncludeGenerated = true; break;
                case "--include-app-common": o.IncludeAppCommon = true; break;
                case "--include-css": o.IncludeCss = true; break;
                case "--exclude-pattern": o.Excludes.Add(Value()); break;
                case "--bindings": o.Bindings = Path.GetFullPath(Value()); break;
                case "--msbuild": o.MSBuild = Path.GetFullPath(Value()); break;
                case "--configuration": o.Configuration = Value(); break;
                case "--platform": o.Platform = Value(); break;
                case "--encoding": o.Encoding = Value(); break;
                case "--line-mode": o.LineMode = Value().ToLowerInvariant(); break;
                case "--help": case "-h": o.Help = true; break;
                default: throw new ArgumentException("不明な引数: " + args[i]);
            }
        }
        if (o.Help) return o;
        if (o.LineMode != "code" && o.LineMode != "physical")
            throw new ArgumentException("--line-mode は code または physical です。");
        if (o.Pages.Count == 0 && o.Directories.Count == 0)
            throw new ArgumentException("--page または --directory を指定してください。");
        foreach (var dir in o.Directories)
        {
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
            o.Pages.AddRange(Paths.EnumerateFiles(dir, o.Recursive)
                .Where(p => p.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) && !Paths.IsBuildPath(p)));
        }
        var pages = o.Pages.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        o.Pages.Clear(); o.Pages.AddRange(pages);
        if (pages.Length == 0) throw new ArgumentException("対象のASPXがありません。");
        foreach (var page in pages)
        {
            if (!File.Exists(page)) throw new FileNotFoundException("対象ASPXがありません。", page);
            if (!page.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("ASPXを指定してください: " + page);
        }
        if (o.Solution.Length == 0)
        {
            for (var dir = new DirectoryInfo(Path.GetDirectoryName(pages[0])!); dir != null; dir = dir.Parent)
            {
                var found = dir.GetFiles("*.sln");
                if (found.Length > 1) throw new ArgumentException("複数のslnがあります。--solution を指定してください。");
                if (found.Length == 1) { o.Solution = found[0].FullName; break; }
            }
        }
        if (!File.Exists(o.Solution)) throw new FileNotFoundException("--solution で既存の.slnを指定してください。", o.Solution);
        return o;
    }

    public bool Excluded(string path)
    {
        if (!IncludeGenerated && new[] { "*.designer.cs", "*.g.cs", "*.g.i.cs" }.Any(p => Paths.Match(path, p))) return true;
        return Excludes.Any(p => Paths.Match(path, p));
    }

    public const string Usage = @"ScreenSteps (.NET Framework 4.8.1 / C# Web Forms)
  ScreenSteps.exe --solution App.sln --page Web\Search.aspx [--page Web\Edit.aspx] --out result
  ScreenSteps.exe --solution App.sln --directory Web\Screens --recursive --out result

  --line-mode code|physical  行数の設定値 (既定: code、両方の値をCSVに出力)
  --exclude-pattern PATTERN  出力・行数から除外。複数指定可 (*, ?, ** に対応)
  --include-generated       *.designer.cs / *.g.cs / *.g.i.cs を含める
  --include-app-common      Global.asax / 登録された自作HTTPモジュールを含める
  --include-css             ローカルCSSとCSSの@importを含める
  --bindings FILE           動的呼び出し・DI・DTO・DLLソースの補足JSON
  --configuration NAME      解析するビルド構成 (既定: Debug)
  --platform NAME           解析するプラットフォーム (既定: AnyCPU)
  --msbuild DIRECTORY       Visual StudioのMSBuild\Current\Binなど
  --encoding auto|NAME      BOM優先。autoはUTF-8、失敗時にShift_JIS
  --help                    ヘルプ

終了コード: 0=規定範囲の解析完了、1=失敗、2=引数エラー、3=確認事項あり
対象アプリケーションの実行は行いません。";
}

internal sealed class BindingsConfig
{
    public Dictionary<string, string[]> TypeMappings { get; set; } = new Dictionary<string, string[]>();
    public Dictionary<string, string[]> Members { get; set; } = new Dictionary<string, string[]>();
    public string[] PreserveTypes { get; set; } = Array.Empty<string>();
    public Dictionary<string, string> AssemblySources { get; set; } = new Dictionary<string, string>();
    public Dictionary<string, string[]> PageFiles { get; set; } = new Dictionary<string, string[]>();
    public static BindingsConfig Read(string? path) => path == null ? new BindingsConfig() :
        new JavaScriptSerializer().Deserialize<BindingsConfig>(File.ReadAllText(path)) ?? throw new ArgumentException("補足JSONが空です。");
}

internal static class Paths
{
    public static bool IsBuildPath(string p) => Regex.IsMatch(p.Replace('\\', '/'), @"/(bin|obj|\.git|\.tools|\.vs|node_modules|packages)(/|$)", RegexOptions.IgnoreCase);
    public static IEnumerable<string> EnumerateFiles(string directory, bool recursive)
    {
        foreach (var file in Directory.EnumerateFiles(directory)) yield return file;
        if (!recursive) yield break;
        foreach (var child in Directory.EnumerateDirectories(directory).Where(d => !IsBuildPath(d) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0))
            foreach (var file in EnumerateFiles(child, true)) yield return file;
    }
    public static string Relative(string root, string path)
    {
        var prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full.Substring(prefix.Length).Replace('\\', '/') : full;
    }
    public static bool Match(string path, string pattern)
    {
        string p = pattern.Replace('\\', '/');
        string target = p.Contains("/") ? path.Replace('\\', '/') : Path.GetFileName(path);
        string regex = Regex.Escape(p).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return Regex.IsMatch(target, "(?:^|/)" + regex + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
