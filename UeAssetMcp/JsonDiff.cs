using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UeAssetMcp;

/// <summary>Structural diff of two JSON documents (properties of two asset versions).</summary>
public static class JsonDiff
{
    public enum Kind { Added, Removed, Changed }

    public sealed record Change(string Path, Kind Kind, string? Left, string? Right)
    {
        public override string ToString() => Kind switch
        {
            Kind.Added => $"+ {Path} = {Right}",
            Kind.Removed => $"- {Path} (was {Left})",
            _ => $"~ {Path}: {Left} -> {Right}"
        };
    }

    /// <summary>Returns the differences (at most maxChanges; <paramref name="total"/> counts all of them).</summary>
    public static List<Change> Diff(JToken? left, JToken? right, int maxChanges, out int total, int maxValueLength = 160)
    {
        var list = new List<Change>();
        var count = 0;
        Walk(left, right, "$", list, ref count, maxChanges, maxValueLength);
        total = count;
        return list;
    }

    public static List<Change> Diff(string leftJson, string rightJson, int maxChanges, out int total)
        => Diff(Parse(leftJson), Parse(rightJson), maxChanges, out total);

    private static JToken Parse(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
        return JToken.ReadFrom(reader);
    }

    private static void Walk(JToken? a, JToken? b, string path, List<Change> list, ref int count, int max, int valLen)
    {
        if (a is null && b is null) return;
        if (a is null) { Add(list, ref count, max, new Change(path, Kind.Added, null, Short(b, valLen))); return; }
        if (b is null) { Add(list, ref count, max, new Change(path, Kind.Removed, Short(a, valLen), null)); return; }

        if (a is JObject oa && b is JObject ob)
        {
            foreach (var p in oa.Properties())
                Walk(p.Value, ob.TryGetValue(p.Name, out var bv) ? bv : null, path + "." + p.Name, list, ref count, max, valLen);
            foreach (var p in ob.Properties())
                if (!oa.ContainsKey(p.Name))
                    Walk(null, p.Value, path + "." + p.Name, list, ref count, max, valLen);
            return;
        }

        if (a is JArray aa && b is JArray ab)
        {
            // Arrays of exports/objects are matched by "Name" when every element has one, otherwise by index.
            if (TryKeyed(aa, out var ka) && TryKeyed(ab, out var kb))
            {
                foreach (var (k, v) in ka) Walk(v, kb.GetValueOrDefault(k), $"{path}[{k}]", list, ref count, max, valLen);
                foreach (var (k, v) in kb) if (!ka.ContainsKey(k)) Walk(null, v, $"{path}[{k}]", list, ref count, max, valLen);
                return;
            }
            var n = Math.Max(aa.Count, ab.Count);
            for (var i = 0; i < n; i++)
                Walk(i < aa.Count ? aa[i] : null, i < ab.Count ? ab[i] : null, $"{path}[{i}]", list, ref count, max, valLen);
            return;
        }

        if (!JToken.DeepEquals(a, b))
            Add(list, ref count, max, new Change(path, Kind.Changed, Short(a, valLen), Short(b, valLen)));
    }

    private static bool TryKeyed(JArray arr, out Dictionary<string, JToken> map)
    {
        map = new Dictionary<string, JToken>(StringComparer.Ordinal);
        if (arr.Count == 0) return false;
        foreach (var el in arr)
        {
            if (el is not JObject o || o["Name"] is not JValue { Type: JTokenType.String } name) return false;
            var key = (string) name!;
            if (!map.TryAdd(key, el)) return false; // duplicate names: fall back to index matching
        }
        return true;
    }

    private static void Add(List<Change> list, ref int count, int max, Change c)
    {
        count++;
        if (list.Count < max) list.Add(c);
    }

    private static string Short(JToken? t, int max)
    {
        if (t is null) return "null";
        var s = t.Type == JTokenType.String ? JsonConvert.ToString((string?) t) : t.ToString(Formatting.None);
        return s.Length <= max ? s : s[..max] + $"... ({s.Length} chars)";
    }
}
