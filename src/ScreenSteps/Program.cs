using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Build.Locator;

namespace ScreenSteps;

internal static class Program
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Options options;
        try { options = Options.Parse(args); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine("--help で使用方法を表示します。"); return 2; }
        if (options.Help) { Console.WriteLine(Options.Usage); return 0; }
        try
        {
            if (options.MSBuild != null) MSBuildLocator.RegisterMSBuildPath(options.MSBuild);
            else
            {
                var instance = MSBuildLocator.QueryVisualStudioInstances().OrderByDescending(i => i.Version).FirstOrDefault();
                if (instance == null) throw new InvalidOperationException("Visual Studio / Build ToolsのMSBuildが見つかりません。--msbuild で指定してください。");
                MSBuildLocator.RegisterInstance(instance);
                Console.WriteLine("MSBuild: " + instance.MSBuildPath);
            }
            return Run(options).GetAwaiter().GetResult();
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 1; }
    }

    // Register the assembly resolver before the CLR loads any workspace/MSBuild types.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> Run(Options options)
    {
        var bindings = BindingsConfig.Read(options.Bindings);
        using (var catalog = await SourceCatalog.Load(options, bindings))
        {
            var reports = options.Pages.Select(page => new ScreenAnalyzer(catalog, options, bindings).Analyze(page)).ToList();
            ReportWriter.Write(reports, options, catalog.Root);
            foreach (var r in reports) Console.WriteLine($"{r.Page}: {r.Files.Count}ファイル / {r.SelectedLines(options)}行 / {r.Status}");
            Console.WriteLine("出力: " + options.Output);
            return reports.Any(r => r.Failed) ? 1 : reports.Any(r => r.Issues.Count > 0) ? 3 : 0;
        }
    }
}
