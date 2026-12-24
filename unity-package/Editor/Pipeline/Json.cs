// Đọc / ghi JSON gọn cho gói (JsonUtility của Unity không đọc được từ điển như info.images của layout.txt).
// Đọc ra: Dictionary<string, object>, List<object>, string, long, double, bool, null.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace PsAssistant.UI.Editor
{
    public static class Json
    {
        public const int MaxDepth = 64;

        sealed class RefEq : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        public static object Parse(string s)
        {
            if (s == null) throw new FormatException("JSON: null input");
            int i = s.Length > 0 && s[0] == '\uFEFF' ? 1 : 0;
            var v = Value(s, ref i, 0);
            Ws(s, ref i);
            if (i != s.Length) throw new FormatException("JSON: unexpected trailing characters at " + i);
            return v;
        }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("JSON nesting exceeds max depth " + MaxDepth);
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON: unexpected end of input");
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Ws(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return d; }
                for (;;)
                {
                    Ws(s, ref i);
                    var k = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i++] != ':') throw new FormatException("JSON: expected ':' at " + i);
                    d[k] = Value(s, ref i, depth + 1);
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return d; }
                    throw new FormatException("JSON: expected ',' or '}' at " + i);
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Ws(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return l; }
                for (;;)
                {
                    l.Add(Value(s, ref i, depth + 1));
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return l; }
                    throw new FormatException("JSON: expected ',' or ']' at " + i);
                }
            }
            if (c == '"') return Str(s, ref i);
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int a = i;
            bool isFloat = false;
            while (i < s.Length)
            {
                char nc = s[i];
                if (nc >= '0' && nc <= '9') { i++; }
                else if (nc == '-' || nc == '+') { i++; }
                else if (nc == '.' || nc == 'e' || nc == 'E') { isFloat = true; i++; }
                else break;
            }
            if (a == i) throw new FormatException("JSON: unexpected value at " + i);
            string num = s.Substring(a, i - a);
            if (!isFloat && long.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv))
                return lv;
            return double.Parse(num, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException("JSON: expected a string at " + i);
            i++;
            int start = i;
            // Đường nhanh: 99% chuỗi (khóa JSON, đường dẫn, base64 DLL/PDB hàng trăm KB) không có '\' -> Substring thẳng, không tạo StringBuilder
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '"')
                {
                    string plain = s.Substring(start, i - start);
                    i++;
                    return plain;
                }
                if (c == '\\') break;
                i++;
            }
            if (i >= s.Length) throw new FormatException("JSON: unterminated string at " + start);
            var b = new StringBuilder(Math.Max(32, (i - start) + 16));
            int seg = start;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"')
                {
                    if (i - 1 > seg) b.Append(s, seg, i - 1 - seg);
                    return b.ToString();
                }
                if (c != '\\') continue;
                if (i - 1 > seg) b.Append(s, seg, i - 1 - seg);
                if (i >= s.Length) throw new FormatException("JSON: unterminated escape at " + i);
                char e = s[i++];
                switch (e)
                {
                    case 'n': b.Append('\n'); break;
                    case 'r': b.Append('\r'); break;
                    case 't': b.Append('\t'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("JSON: truncated unicode escape at " + i);
                        b.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: b.Append(e); break;
                }
                seg = i;
            }
            throw new FormatException("JSON: unterminated string at " + start);
        }

        public static string Write(object v)
        {
            var b = new StringBuilder(256);
            var seen = new HashSet<object>(new RefEq());
            W(b, v, 0, seen);
            return b.ToString();
        }

        static void WriteStr(StringBuilder b, string s)
        {
            b.Append('"');
            int seg = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '"' && c != '\\' && c >= 32) continue;
                if (i > seg) b.Append(s, seg, i - seg);
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c == '\n') b.Append("\\n");
                else if (c == '\r') b.Append("\\r");
                else if (c == '\t') b.Append("\\t");
                else b.Append("\\u").Append(((int)c).ToString("x4"));
                seg = i + 1;
            }
            if (seg == 0) b.Append(s);
            else if (seg < s.Length) b.Append(s, seg, s.Length - seg);
            b.Append('"');
        }

        static void W(StringBuilder b, object v, int depth, HashSet<object> seen)
        {
            if (depth > MaxDepth) throw new InvalidOperationException("JSON nesting exceeds max depth " + MaxDepth);
            switch (v)
            {
                case null: b.Append("null"); break;
                case string s: WriteStr(b, s); break;
                case bool x: b.Append(x ? "true" : "false"); break;
                case int x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case long x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case uint x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case ulong x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case short x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case ushort x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case byte x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case sbyte x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case decimal x: b.Append(x.ToString(CultureInfo.InvariantCulture)); break;
                case float x:
                    if (float.IsNaN(x) || float.IsInfinity(x)) b.Append("null");
                    else b.Append(x.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case double x:
                    if (double.IsNaN(x) || double.IsInfinity(x)) b.Append("null");
                    else b.Append(x.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case Dictionary<string, object> dict:
                {
                    if (!seen.Add(dict)) throw new InvalidOperationException("JSON: circular reference detected");
                    try
                    {
                        b.Append('{');
                        bool firstEntry = true;
                        foreach (var kv in dict)
                        {
                            if (!firstEntry) b.Append(',');
                            firstEntry = false;
                            WriteStr(b, kv.Key ?? "");
                            b.Append(':');
                            W(b, kv.Value, depth + 1, seen);
                        }
                        b.Append('}');
                    }
                    finally { seen.Remove(dict); }
                    break;
                }
                case List<string> sl:
                {
                    b.Append('[');
                    for (int idx = 0; idx < sl.Count; idx++)
                    {
                        if (idx > 0) b.Append(',');
                        if (sl[idx] == null) b.Append("null");
                        else WriteStr(b, sl[idx]);
                    }
                    b.Append(']');
                    break;
                }
                case List<object> ol:
                {
                    if (!seen.Add(ol)) throw new InvalidOperationException("JSON: circular reference detected");
                    try
                    {
                        b.Append('[');
                        for (int idx = 0; idx < ol.Count; idx++)
                        {
                            if (idx > 0) b.Append(',');
                            W(b, ol[idx], depth + 1, seen);
                        }
                        b.Append(']');
                    }
                    finally { seen.Remove(ol); }
                    break;
                }
                case IDictionary d:
                {
                    if (!seen.Add(d)) throw new InvalidOperationException("JSON: circular reference detected");
                    try
                    {
                        b.Append('{');
                        bool first = true;
                        foreach (DictionaryEntry e in d)
                        {
                            if (!first) b.Append(',');
                            first = false;
                            WriteStr(b, e.Key != null ? e.Key.ToString() : "");
                            b.Append(':');
                            W(b, e.Value, depth + 1, seen);
                        }
                        b.Append('}');
                    }
                    finally { seen.Remove(d); }
                    break;
                }
                case IEnumerable l:
                {
                    bool track = !v.GetType().IsValueType && !(v is string);
                    if (track && !seen.Add(v)) throw new InvalidOperationException("JSON: circular reference detected");
                    try
                    {
                        b.Append('[');
                        bool f = true;
                        foreach (var x in l) { if (!f) b.Append(','); f = false; W(b, x, depth + 1, seen); }
                        b.Append(']');
                    }
                    finally { if (track) seen.Remove(v); }
                    break;
                }
                default: WriteStr(b, v.ToString()); break;
            }
        }

        // tiện đọc
        public static Dictionary<string, object> Obj(object o, string k) => (o as Dictionary<string, object>) != null && ((Dictionary<string, object>)o).TryGetValue(k, out var v) ? v as Dictionary<string, object> : null;
        public static List<object> Arr(object o, string k) => (o as Dictionary<string, object>) != null && ((Dictionary<string, object>)o).TryGetValue(k, out var v) ? v as List<object> : null;
        public static string S(object o, string k, string def = "") => (o as Dictionary<string, object>) != null && ((Dictionary<string, object>)o).TryGetValue(k, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : def;
        public static float F(object o, string k, float def = 0)
        {
            if (!(o is Dictionary<string, object> d) || !d.TryGetValue(k, out var v) || v == null) return def;
            if (v is double dv) return (float)dv;
            if (v is long lv) return lv;
            if (v is int iv) return iv;
            if (v is float fv) return fv;
            if (v is decimal mv) return (float)mv;
            if (v is IConvertible)
            {
                try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); }
                catch { return def; }
            }
            return def;
        }
        public static bool Has(object o, string k) => (o as Dictionary<string, object>)?.ContainsKey(k) == true;
    }
}
