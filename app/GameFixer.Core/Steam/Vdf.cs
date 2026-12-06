using System.Text;

namespace GameFixer.Steam;

/// <summary>
/// Reader/writer for Valve's text KeyValues format (.vdf / .acf).
/// Keys keep their order; lookups ignore case (Steam itself is inconsistent,
/// e.g. "apps" vs "Apps" in localconfig.vdf).
/// </summary>
public sealed class VdfObject
{
    public List<KeyValuePair<string, object>> Entries { get; } = new();

    public object? this[string key]
    {
        get
        {
            foreach (var e in Entries)
                if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) return e.Value;
            return null;
        }
    }

    public string? GetString(string key) => this[key] as string;
    public VdfObject? GetObject(string key) => this[key] as VdfObject;

    public VdfObject GetOrAddObject(string key)
    {
        if (GetObject(key) is { } existing) return existing;
        var obj = new VdfObject();
        Entries.Add(new(key, obj));
        return obj;
    }

    public void SetString(string key, string value)
    {
        for (int i = 0; i < Entries.Count; i++)
        {
            if (string.Equals(Entries[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                Entries[i] = new(Entries[i].Key, value);
                return;
            }
        }
        Entries.Add(new(key, value));
    }

    public bool Remove(string key) =>
        Entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)) > 0;

    /// <summary>Walk a path of nested objects, e.g. ("Software","Valve","Steam","apps").</summary>
    public VdfObject? Path(params string[] keys)
    {
        VdfObject? cur = this;
        foreach (var k in keys) cur = cur?.GetObject(k);
        return cur;
    }
}

public static class Vdf
{
    public static VdfObject Parse(string text)
    {
        int pos = 0;
        var root = new VdfObject();
        ParseBody(text, ref pos, root, topLevel: true);
        return root;
    }

    public static VdfObject Load(string path) => Parse(File.ReadAllText(path));

    private static void ParseBody(string s, ref int pos, VdfObject into, bool topLevel)
    {
        while (true)
        {
            var key = NextToken(s, ref pos);
            if (key == null)
            {
                if (!topLevel) throw new FormatException("VDF: unexpected end of file");
                return;
            }
            if (key == "}")
            {
                if (topLevel) throw new FormatException("VDF: unexpected '}'");
                return;
            }
            var value = NextToken(s, ref pos) ?? throw new FormatException($"VDF: no value for '{key}'");
            if (value == "{")
            {
                var child = new VdfObject();
                ParseBody(s, ref pos, child, topLevel: false);
                into.Entries.Add(new(key, child));
            }
            else
            {
                into.Entries.Add(new(key, value));
            }
            SkipConditional(s, ref pos);
        }
    }

    // Some Valve files have [$WIN32]-style conditionals after a value; ignore them.
    private static void SkipConditional(string s, ref int pos)
    {
        int p = pos;
        while (p < s.Length && (s[p] == ' ' || s[p] == '\t')) p++;
        if (p < s.Length && s[p] == '[')
        {
            int end = s.IndexOf(']', p);
            if (end > 0) pos = end + 1;
        }
    }

    /// <summary>Returns a quoted string's contents, "{" or "}", a bare word, or null at EOF.</summary>
    private static string? NextToken(string s, ref int pos)
    {
        while (pos < s.Length)
        {
            char c = s[pos];
            if (char.IsWhiteSpace(c)) { pos++; continue; }
            if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
            {
                while (pos < s.Length && s[pos] != '\n') pos++;
                continue;
            }
            break;
        }
        if (pos >= s.Length) return null;

        char ch = s[pos];
        if (ch == '{' || ch == '}') { pos++; return ch.ToString(); }

        var sb = new StringBuilder();
        if (ch == '"')
        {
            pos++;
            while (pos < s.Length && s[pos] != '"')
            {
                if (s[pos] == '\\' && pos + 1 < s.Length)
                {
                    pos++;
                    sb.Append(s[pos] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var o => o });
                }
                else sb.Append(s[pos]);
                pos++;
            }
            if (pos >= s.Length) throw new FormatException("VDF: unterminated string");
            pos++;  // closing quote
            return sb.ToString();
        }
        while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] != '{' && s[pos] != '}' && s[pos] != '"')
            sb.Append(s[pos++]);
        return sb.ToString();
    }

    public static string Serialize(VdfObject root)
    {
        var sb = new StringBuilder();
        Write(sb, root, 0);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, VdfObject obj, int depth)
    {
        var indent = new string('\t', depth);
        foreach (var (key, value) in obj.Entries)
        {
            if (value is VdfObject child)
            {
                sb.Append(indent).Append(Quote(key)).Append('\n');
                sb.Append(indent).Append("{\n");
                Write(sb, child, depth + 1);
                sb.Append(indent).Append("}\n");
            }
            else
            {
                sb.Append(indent).Append(Quote(key)).Append("\t\t").Append(Quote((string)value)).Append('\n');
            }
        }
    }

    private static string Quote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
}
