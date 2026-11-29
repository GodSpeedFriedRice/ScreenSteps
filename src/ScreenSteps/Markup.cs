using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis.Text;

namespace ScreenSteps;

internal sealed class CodeRegion
{
    public TextSpan Span { get; set; }
    public bool Expression { get; set; }
    public bool Script { get; set; }
}

internal sealed class MarkupFile
{
    public string Path { get; set; } = "";
    public string Text { get; set; } = "";
    public Dictionary<string, string> Directive { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Handlers { get; } = new HashSet<string>(StringComparer.Ordinal);
    public HashSet<string> BindingNames { get; } = new HashSet<string>(StringComparer.Ordinal);
    public List<string> Related { get; } = new List<string>();
    public List<string> Css { get; } = new List<string>();
    public List<Tuple<string, string>> DataMethods { get; } = new List<Tuple<string, string>>();
    public List<string> ItemTypes { get; } = new List<string>();
    public List<string> Imports { get; } = new List<string>();
    public List<Tuple<string, Dictionary<string, string>>> ServerControls { get; } = new List<Tuple<string, Dictionary<string, string>>>();
    public List<CodeRegion> Code { get; } = new List<CodeRegion>();
    public bool AutoBindAll { get; set; }
    public string TypeName => Directive.TryGetValue("Inherits", out var t) ? t : "";
    public bool AutoEvents => !Directive.TryGetValue("AutoEventWireup", out var a) || !a.Equals("false", StringComparison.OrdinalIgnoreCase);
    public string? SyntheticType { get; set; }

    internal static readonly Regex Attributes = new Regex(@"(?<name>[\w:.-]+)\s*=\s*(?:""(?<value>[^""]*)""|'(?<value>[^']*)'|(?<value>[^\s>]+))", RegexOptions.Singleline);
    internal static readonly Regex Tags = new Regex(@"<(?<tag>[\w:.-]+)\b(?<attrs>(?:[^'""<>]|""[^""]*""|'[^']*')*)>", RegexOptions.Singleline);

    public static Dictionary<string, string> Attrs(string s) => Attributes.Matches(s).Cast<Match>()
        .GroupBy(m => m.Groups["name"].Value, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => System.Net.WebUtility.HtmlDecode(g.Last().Groups["value"].Value), StringComparer.OrdinalIgnoreCase);

    public static MarkupFile Read(string path, string root, Options options)
    {
        var f = new MarkupFile { Path = path, Text = TextFiles.Read(path, options.Encoding) };
        string cleaned = Regex.Replace(f.Text, @"<%--.*?--%>|<!--.*?-->", m => new string(' ', m.Length), RegexOptions.Singleline);
        foreach (Match m in Regex.Matches(cleaned, @"<%@\s*(?<kind>\w+)\s+(?<attrs>.*?)%>", RegexOptions.Singleline))
        {
            var attrs = Attrs(m.Groups["attrs"].Value);
            string kind = m.Groups["kind"].Value;
            if (kind.Equals("Import", StringComparison.OrdinalIgnoreCase) && attrs.TryGetValue("Namespace", out var imported)) f.Imports.Add(imported);
            if (new[] { "Page", "Master", "Control", "Application" }.Contains(kind, StringComparer.OrdinalIgnoreCase))
                foreach (var a in attrs) f.Directive[a.Key] = a.Value;
            if (kind.Equals("Register", StringComparison.OrdinalIgnoreCase) && attrs.TryGetValue("Src", out var src) &&
                attrs.TryGetValue("TagPrefix", out var prefix) && attrs.TryGetValue("TagName", out var tagName) &&
                Regex.IsMatch(cleaned, @"<" + Regex.Escape(prefix + ":" + tagName) + @"\b", RegexOptions.IgnoreCase)) f.Related.Add(Resolve(path, root, src));
            if (kind.Equals("MasterType", StringComparison.OrdinalIgnoreCase) && attrs.TryGetValue("VirtualPath", out var master)) f.Related.Add(Resolve(path, root, master));
            if (kind.Equals("Register", StringComparison.OrdinalIgnoreCase) && attrs.TryGetValue("Namespace", out var ns) && attrs.TryGetValue("TagPrefix", out var serverPrefix))
                foreach (Match tag in Tags.Matches(cleaned).Cast<Match>().Where(t => t.Groups["tag"].Value.StartsWith(serverPrefix + ":", StringComparison.OrdinalIgnoreCase)))
                    f.ServerControls.Add(Tuple.Create(ns + "." + tag.Groups["tag"].Value.Substring(serverPrefix.Length + 1), Attrs(tag.Groups["attrs"].Value)));
        }
        if (f.Directive.TryGetValue("MasterPageFile", out var mp)) f.Related.Add(Resolve(path, root, mp));
        foreach (Match m in Tags.Matches(cleaned))
        {
            var attrs = Attrs(m.Groups["attrs"].Value);
            bool serverControl = m.Groups["tag"].Value.Contains(":") || (attrs.TryGetValue("runat", out var runat) && runat.Equals("server", StringComparison.OrdinalIgnoreCase));
            string controlName = m.Groups["tag"].Value.Split(':').Last();
            if ((controlName.Equals("GridView", StringComparison.OrdinalIgnoreCase) && (!attrs.TryGetValue("AutoGenerateColumns", out var autoColumns) || !autoColumns.Equals("false", StringComparison.OrdinalIgnoreCase))) ||
                (controlName.Equals("DetailsView", StringComparison.OrdinalIgnoreCase) && (!attrs.TryGetValue("AutoGenerateRows", out var autoRows) || !autoRows.Equals("false", StringComparison.OrdinalIgnoreCase)))) f.AutoBindAll = true;
            foreach (var fieldAttribute in new[] { "DataField", "DataTextField", "DataValueField", "DataKeyNames", "DataNavigateUrlFields" })
                if (attrs.TryGetValue(fieldAttribute, out var fields)) foreach (var field in fields.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0)) f.BindingNames.Add(field);
            foreach (var a in attrs)
                if (serverControl && a.Key.StartsWith("On", StringComparison.OrdinalIgnoreCase) && !a.Key.StartsWith("OnClient", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(a.Value, @"^\w+$")) f.Handlers.Add(a.Value);
            if (attrs.TryGetValue("ItemType", out var itemType)) f.ItemTypes.Add(itemType);
            if (attrs.TryGetValue("TypeName", out var typeName))
                foreach (var name in new[] { "SelectMethod", "InsertMethod", "UpdateMethod", "DeleteMethod", "SelectCountMethod" })
                    if (attrs.TryGetValue(name, out var method)) f.DataMethods.Add(Tuple.Create(typeName, method));
            foreach (var name in new[] { "SelectMethod", "InsertMethod", "UpdateMethod", "DeleteMethod" })
                if (!attrs.ContainsKey("TypeName") && attrs.TryGetValue(name, out var method) && Regex.IsMatch(method, @"^\w+$")) f.Handlers.Add(method);
            if (m.Groups["tag"].Value.Equals("link", StringComparison.OrdinalIgnoreCase) && attrs.TryGetValue("href", out var href) &&
                (attrs.TryGetValue("rel", out var rel) && rel.IndexOf("stylesheet", StringComparison.OrdinalIgnoreCase) >= 0)) f.Css.Add(href);
        }
        foreach (Match m in Regex.Matches(cleaned, @"\b(?:Eval|Bind)\s*\(\s*[""'](?<name>[^""']+)[""']"))
            f.BindingNames.Add(m.Groups["name"].Value);
        var scripts = Regex.Matches(cleaned, @"<script\b(?<attrs>(?:[^'""<>]|""[^""]*""|'[^']*')*)>(?<code>.*?)</script\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in scripts)
            if (Attrs(m.Groups["attrs"].Value).TryGetValue("runat", out var v) && v.Equals("server", StringComparison.OrdinalIgnoreCase))
                f.Code.Add(new CodeRegion { Span = new TextSpan(m.Groups["code"].Index, m.Groups["code"].Length), Script = true });
        foreach (Match m in Regex.Matches(cleaned, @"<%(?<kind>[@=#: $]?)(?<code>.*?)%>", RegexOptions.Singleline))
        {
            string kind = m.Groups["kind"].Value;
            if (kind == "@" || kind == "$" || f.Code.Any(c => c.Span.Contains(m.Index))) continue;
            f.Code.Add(new CodeRegion { Span = new TextSpan(m.Groups["code"].Index, m.Groups["code"].Length), Expression = kind == "=" || kind == "#" || kind == ":" });
        }
        return f;
    }

    public static string Resolve(string from, string root, string reference)
    {
        string value = reference.Split('?', '#')[0].Replace('/', System.IO.Path.DirectorySeparatorChar);
        if (value.StartsWith("~")) return System.IO.Path.GetFullPath(System.IO.Path.Combine(root, value.Substring(1).TrimStart('\\', '/')));
        if (value.StartsWith("\\")) return System.IO.Path.GetFullPath(System.IO.Path.Combine(root, value.TrimStart('\\')));
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(from)!, value));
    }
}

internal static class TextFiles
{
    public static string Read(string path, string encoding)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && ((bytes[0] == 0xff && bytes[1] == 0xfe) || (bytes[0] == 0xfe && bytes[1] == 0xff)))
            return File.ReadAllText(path, Encoding.Unicode);
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (!encoding.Equals("auto", StringComparison.OrdinalIgnoreCase)) return Encoding.GetEncoding(encoding).GetString(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(932).GetString(bytes); }
    }

    public static IEnumerable<XElement> ConfigElements(string root, string pageDirectory, string name)
    {
        var dirs = new Stack<string>();
        for (string? d = pageDirectory; d != null && (d.Equals(root, StringComparison.OrdinalIgnoreCase) || d.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)); d = System.IO.Path.GetDirectoryName(d)) dirs.Push(d);
        while (dirs.Count > 0)
        {
            string path = System.IO.Path.Combine(dirs.Pop(), "web.config");
            if (!File.Exists(path)) continue;
            var doc = XDocument.Parse(Read(path, "auto"));
            foreach (var e in doc.Descendants(name).Where(e => !e.Ancestors("location").Any())) yield return e;
        }
    }
}
