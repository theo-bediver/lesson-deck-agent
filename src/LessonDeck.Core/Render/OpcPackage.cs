using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace LessonDeck.Render;

/// <summary>
/// A minimal Open Packaging Conventions reader/writer (the zip + XML format behind .pptx and .docx).
/// Part names are stored without the leading slash, e.g. "ppt/slides/slide1.xml".
/// On save, parts that are no longer reachable through relationships are dropped, so removed slides leave nothing behind.
/// </summary>
public sealed class OpcPackage
{
    public const string RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    public const string CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    public const string RT = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    public record Rel(string Id, string Type, string Target, bool External);

    readonly Dictionary<string, byte[]> _parts = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _defaults = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _overrides = new(StringComparer.Ordinal);

    public static OpcPackage Open(string path) => Open(File.ReadAllBytes(path));

    public static OpcPackage Open(byte[] zipBytes)
    {
        var pkg = new OpcPackage();
        using var z = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        foreach (var e in z.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            using var s = e.Open();
            var ms = new MemoryStream();
            s.CopyTo(ms);
            var name = e.FullName.TrimStart('/');
            if (name == "[Content_Types].xml") pkg.LoadContentTypes(ms.ToArray());
            else pkg._parts[name] = ms.ToArray();
        }
        return pkg;
    }

    public static OpcPackage Empty()
    {
        var pkg = new OpcPackage();
        pkg._defaults["rels"] = "application/vnd.openxmlformats-package.relationships+xml";
        pkg._defaults["xml"] = "application/xml";
        return pkg;
    }

    void LoadContentTypes(byte[] xml)
    {
        var d = XDocument.Load(new MemoryStream(xml));
        XNamespace ns = CtNs;
        foreach (var e in d.Root!.Elements(ns + "Default")) _defaults[(string)e.Attribute("Extension")!] = (string)e.Attribute("ContentType")!;
        foreach (var e in d.Root!.Elements(ns + "Override")) _overrides[((string)e.Attribute("PartName")!).TrimStart('/')] = (string)e.Attribute("ContentType")!;
    }

    public bool Has(string part) => _parts.ContainsKey(part);
    public IEnumerable<string> PartNames => _parts.Keys;
    public byte[] Bytes(string part) => _parts[part];

    public string? ContentType(string part)
    {
        if (_overrides.TryGetValue(part, out var t)) return t;
        var ext = Path.GetExtension(part).TrimStart('.');
        return _defaults.TryGetValue(ext, out var d) ? d : null;
    }

    public XDocument Xml(string part) => XDocument.Load(new MemoryStream(_parts[part]), LoadOptions.PreserveWhitespace);

    public void SetXml(string part, XDocument doc, string? contentType = null)
    {
        var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            doc.Save(w);
        Put(part, ms.ToArray(), contentType);
    }

    public void SetXml(string part, string xml, string? contentType = null) =>
        Put(part, Encoding.UTF8.GetBytes(xml.StartsWith("<?xml") ? xml : "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" + xml), contentType);

    public void Put(string part, byte[] data, string? contentType = null)
    {
        _parts[part] = data;
        if (contentType != null)
        {
            var ext = Path.GetExtension(part).TrimStart('.');
            if (_defaults.TryGetValue(ext, out var d) && d == contentType) _overrides.Remove(part);
            else if (ext is "png" or "jpeg" or "jpg" or "gif" or "bmp" && !_overrides.ContainsKey(part)) _defaults.TryAdd(ext, contentType);
            else _overrides[part] = contentType;
        }
    }

    public void Remove(string part)
    {
        _parts.Remove(part);
        _overrides.Remove(part);
        _parts.Remove(RelsPath(part));
    }

    /// <summary>A part name not used yet: NextName("ppt/slides/slide{0}.xml").</summary>
    public string NextName(string pattern)
    {
        for (int i = 1; ; i++)
        {
            var n = string.Format(pattern, i);
            if (!_parts.ContainsKey(n)) return n;
        }
    }

    // ---------------- relationships ----------------
    public static string RelsPath(string part)
    {
        if (part == "") return "_rels/.rels";
        var dir = part.Contains('/') ? part[..part.LastIndexOf('/')] : "";
        var file = part[(part.LastIndexOf('/') + 1)..];
        return (dir == "" ? "" : dir + "/") + "_rels/" + file + ".rels";
    }

    public List<Rel> Rels(string part)
    {
        var rp = RelsPath(part);
        if (!_parts.ContainsKey(rp)) return [];
        XNamespace ns = RelNs;
        return Xml(rp).Root!.Elements(ns + "Relationship").Select(e => new Rel(
            (string)e.Attribute("Id")!, (string)e.Attribute("Type")!, (string)e.Attribute("Target")!,
            (string?)e.Attribute("TargetMode") == "External")).ToList();
    }

    public void SetRels(string part, IEnumerable<Rel> rels)
    {
        XNamespace ns = RelNs;
        var root = new XElement(ns + "Relationships",
            rels.Select(r =>
            {
                var e = new XElement(ns + "Relationship", new XAttribute("Id", r.Id), new XAttribute("Type", r.Type), new XAttribute("Target", r.Target));
                if (r.External) e.Add(new XAttribute("TargetMode", "External"));
                return e;
            }));
        SetXml(RelsPath(part), new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root));
    }

    /// <summary>Absolute part name of a relationship target.</summary>
    public static string Resolve(string sourcePart, string target)
    {
        if (target.StartsWith('/')) return Normalize(target.TrimStart('/'));
        var dir = sourcePart.Contains('/') ? sourcePart[..sourcePart.LastIndexOf('/')] : "";
        return Normalize(dir == "" ? target : dir + "/" + target);
    }

    static string Normalize(string p)
    {
        var stack = new List<string>();
        foreach (var seg in Uri.UnescapeDataString(p).Split('/'))
        {
            if (seg == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else if (seg != "." && seg != "") stack.Add(seg);
        }
        return string.Join('/', stack);
    }

    /// <summary>Relative target from source to part (both absolute part names).</summary>
    public static string RelativeTarget(string sourcePart, string part)
    {
        var src = sourcePart.Contains('/') ? sourcePart[..sourcePart.LastIndexOf('/')].Split('/') : [];
        var dst = part.Split('/');
        int common = 0;
        while (common < src.Length && common < dst.Length - 1 && src[common] == dst[common]) common++;
        var up = Enumerable.Repeat("..", src.Length - common);
        return string.Join('/', up.Concat(dst.Skip(common)));
    }

    public string AddRel(string sourcePart, string type, string targetPart)
    {
        var rels = Rels(sourcePart);
        var used = rels.Select(r => r.Id).ToHashSet();
        int k = 1;
        while (used.Contains("rId" + k)) k++;
        var id = "rId" + k;
        rels.Add(new Rel(id, type, RelativeTarget(sourcePart, targetPart), false));
        SetRels(sourcePart, rels);
        return id;
    }

    public string? Related(string sourcePart, string typeSuffix) =>
        Rels(sourcePart).Where(r => !r.External && r.Type.EndsWith("/" + typeSuffix)).Select(r => Resolve(sourcePart, r.Target)).FirstOrDefault();

    // ---------------- saving ----------------
    HashSet<string> Reachable()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var todo = new Stack<string>();
        todo.Push("");
        while (todo.Count > 0)
        {
            var p = todo.Pop();
            foreach (var r in Rels(p))
            {
                if (r.External) continue;
                var t = Resolve(p, r.Target);
                if (_parts.ContainsKey(t) && seen.Add(t)) todo.Push(t);
            }
        }
        return seen;
    }

    public byte[] ToBytes()
    {
        var keep = Reachable();
        var names = _parts.Keys.Where(n => keep.Contains(n)).ToList();
        names.AddRange(_parts.Keys.Where(n => n.EndsWith(".rels") && (n == "_rels/.rels" || keep.Contains(OwnerOfRels(n)))));
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            Write(z, "[Content_Types].xml", ContentTypesXml(names));
            foreach (var n in names.Distinct().OrderBy(n => n == "_rels/.rels" ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal))
                Write(z, n, _parts[n]);
        }
        return ms.ToArray();
    }

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, ToBytes());
        File.Move(tmp, path, true);
    }

    static string OwnerOfRels(string relsPart)
    {
        var i = relsPart.LastIndexOf("_rels/", StringComparison.Ordinal);
        return relsPart[..i] + relsPart[(i + 6)..^5];
    }

    static void Write(ZipArchive z, string name, byte[] data)
    {
        var e = z.CreateEntry(name, CompressionLevel.Optimal);
        using var s = e.Open();
        s.Write(data);
    }

    byte[] ContentTypesXml(List<string> names)
    {
        XNamespace ns = CtNs;
        var root = new XElement(ns + "Types");
        var exts = names.Select(n => Path.GetExtension(n).TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, t) in _defaults.Where(kv => exts.Contains(kv.Key) || kv.Key is "rels" or "xml"))
            root.Add(new XElement(ns + "Default", new XAttribute("Extension", ext), new XAttribute("ContentType", t)));
        foreach (var n in names.Where(n => _overrides.ContainsKey(n)).Distinct().Order(StringComparer.Ordinal))
            root.Add(new XElement(ns + "Override", new XAttribute("PartName", "/" + n), new XAttribute("ContentType", _overrides[n])));
        var ms = new MemoryStream();
        using (var w = System.Xml.XmlWriter.Create(ms, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root).Save(w);
        return ms.ToArray();
    }
}
