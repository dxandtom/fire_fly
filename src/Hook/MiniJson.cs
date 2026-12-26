// 轻量 JSON 解析与序列化（供 --hook 路径使用，不加载 System.Web.Extensions）
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace FireflyPet
{
    // ---------------------------------------------------------------- Claude Code hook

    // 插件的 hooks.json 以 `FireflyPet.exe --hook` 调用：Claude Code 把事件 JSON 写到 stdin，
    // 这里精简后追加到 events.jsonl，桌宠自己去读。必须快、必须安静：不向 stdout 输出任何内容
    // （UserPromptSubmit 的 stdout 会进上下文），永远返回 0。
    // hook 每次都是新起的进程：加载 JavaScriptSerializer（System.Web.Extensions）就要 40ms 左右，
    // 所以 hook 用这个只有几十行的小解析器；桌宠自己仍用 Json 类
    static class MiniJson
    {
        public static Dictionary<string, object> Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { int i = 0; return Value(s, ref i) as Dictionary<string, object>; } catch { return null; }
        }

        // A retained JSONL row must be a complete object. A valid prefix does
        // not make an unparsed suffix safe to copy into the new queue.
        internal static Dictionary<string, object> ParseLine(string s)
        {
            try
            {
                int i = 0;
                var row = ReadValue(s, ref i, 100) as Dictionary<string, object>;
                Ws(s, ref i);
                return i == s.Length ? row : null;
            }
            catch { return null; }
        }

        static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i)
        {
            return ReadValue(s, ref i, int.MaxValue);
        }

        static object ReadValue(string s, ref int i, int remaining)
        {
            if (remaining <= 0) throw new FormatException();
            Ws(s, ref i);
            if (i >= s.Length) throw new FormatException();
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++; Ws(s, ref i);
                if (i >= s.Length) throw new FormatException();
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Ws(s, ref i);
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (i >= s.Length || s[i++] != ':') throw new FormatException();
                    d[k] = ReadValue(s, ref i, remaining - 1);
                    Ws(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    char n = s[i++];
                    if (n == '}') return d;
                    if (n != ',') throw new FormatException();
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++; Ws(s, ref i);
                if (i >= s.Length) throw new FormatException();
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(ReadValue(s, ref i, remaining - 1));
                    Ws(s, ref i);
                    if (i >= s.Length) throw new FormatException();
                    char n = s[i++];
                    if (n == ']') return l;
                    if (n != ',') throw new FormatException();
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int st = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == st) throw new FormatException();
            string num = s.Substring(st, i - st);
            long lv;
            if (long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out lv)) return lv;
            return double.Parse(num, CultureInfo.InvariantCulture);
        }

        static string Str(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') throw new FormatException();
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw new FormatException();
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException();
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException();
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: sb.Append(e); break;
                }
            }
        }

        public static string Write(object v)
        {
            var sb = new StringBuilder();
            W(sb, v);
            return sb.ToString();
        }

        static void W(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is string) { Q(sb, (string)v); return; }
            var d = v as IDictionary<string, object>;
            if (d != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in d) { if (!first) sb.Append(','); first = false; Q(sb, kv.Key); sb.Append(':'); W(sb, kv.Value); }
                sb.Append('}');
                return;
            }
            var l = v as System.Collections.IEnumerable;
            if (l != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (var x in l) { if (!first) sb.Append(','); first = false; W(sb, x); }
                sb.Append(']');
                return;
            }
            if (v is double || v is float)
            {
                double dv = Convert.ToDouble(v);
                sb.Append(double.IsNaN(dv) || double.IsInfinity(dv) ? "0" : dv.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
        }

        static void Q(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
        }
    }
}
