using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace RuHook
{
    /// <summary>Runtime string translator hooking into SpriteBatch.DrawString / SpriteFont.MeasureString.</summary>
    public static class RuText
    {
        static readonly object _lock = new object();
        static readonly object _beatLock = new object();
        static int _draws;

        /// <summary>Writable log directory: the game Data folder when allowed, otherwise %LocalAppData%\ZeroFallsRU.</summary>
        static string _logDir;
        static string LogDir()
        {
            if (_logDir != null) return _logDir;
            string best = null;
            try
            {
                string g = Path.Combine(BaseDir(), "Data");
                try { Directory.CreateDirectory(g); } catch { }
                string probe = Path.Combine(g, ".rw_" + Guid.NewGuid().ToString("N") + ".tmp");
                try { File.WriteAllText(probe, "x"); File.Delete(probe); best = g; } catch { }
            }
            catch { }
            if (best == null)
            {
                try
                {
                    string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeroFallsRU");
                    Directory.CreateDirectory(root);
                    best = root;
                }
                catch { best = BaseDir(); }
            }
            _logDir = best;
            return best;
        }

        /// <summary>Appends a timestamped heartbeat so a crash can be traced to the last thing the hook did.</summary>
        public static void Beat(string tag)
        {
            // Сердцебиение пишется только в отладочных режимах (ZF_DEBUG/ZF_TRACE): в обычном
            // запуске игра не должна создавать никаких файлов, а частые события (null-вход,
            // рекурсивный гард) не должны превращаться в мегабайты на диске.
            if (!DebugHits && !TraceMisses) return;
            try
            {
                lock (_beatLock)
                {
                    string dir = LogDir();
                    string path = Path.Combine(dir, "hook_beat.txt");
                    try
                    {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > 1048576) return;
                    }
                    catch { }
                    File.AppendAllText(path,
                        DateTime.Now.ToString("HH:mm:ss") + "\t" + tag + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        static RuText()
        {
            try
            {
#if TEST_RIG
                try { RuTest.Init(); } catch { }
#endif
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    try
                    {
                        Exception ex = e.ExceptionObject as Exception;
                        string dir = LogDir();
                        File.AppendAllText(Path.Combine(dir, "hook_crash.txt"),
                            DateTime.Now.ToString("HH:mm:ss") + "\tunhandled\t" +
                            (ex == null ? "unknown" : ex.GetType().FullName + ": " + ex.Message) + Environment.NewLine +
                            (ex == null ? "" : ex.StackTrace) + Environment.NewLine, new UTF8Encoding(false));
                    }
                    catch { }
                };
                if (DebugHits) Beat("boot");

            }
            catch { }
        }

        static Dictionary<string, string> _map;
        static volatile bool _ready;
        static readonly HashSet<string> _logged = new HashSet<string>(StringComparer.Ordinal);
        static StreamWriter _log;
        public static bool Enabled = true;
        public static bool LogMissing = Environment.GetEnvironmentVariable("ZF_DEBUG") == "1";
        public static bool Disable = Environment.GetEnvironmentVariable("ZF_RAW") == "1";

        public static bool DebugHits = Environment.GetEnvironmentVariable("ZF_DEBUG") == "1";

        /// <summary>ZF_DUMP=1: log every distinct string that reaches the translator (diagnostics).</summary>
        public static bool DumpAll = Environment.GetEnvironmentVariable("ZF_DUMP") == "1";
        static readonly object _dumpLock = new object();
        static HashSet<string> _dumpSeen;

        static void Dump(string text)
        {
            if (!DumpAll || string.IsNullOrEmpty(text) || text.Length > 300) return;
            try
            {
                lock (_dumpLock)
                {
                    if (_dumpSeen == null) _dumpSeen = new HashSet<string>(StringComparer.Ordinal);
                    if (_dumpSeen.Count >= 20000 || !_dumpSeen.Add(text)) return;
                    File.AppendAllText(Path.Combine(LogDir(), "all_texts.txt"),
                        text.Replace("\r", " ").Replace("\n", "\\n") + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
        public static int Hits;
        public static int Fallbacks;
        public static bool TraceMisses = Environment.GetEnvironmentVariable("ZF_TRACE") == "1";
        static readonly HashSet<string> _tracedSet = new HashSet<string>(StringComparer.Ordinal);
        static void TraceMissing(string text)
        {
            if (!TraceMisses || text == null || text.Length == 0 || text.Length > 300) return;
            try
            {
                if (text.IndexOf(":\\", StringComparison.Ordinal) >= 0) return;
                bool first;
                lock (_tracedSet) { first = _tracedSet.Add(text); }
                if (!first || _tracedSet.Count > 400) return;
                string dir = LogDir();
                File.AppendAllText(Path.Combine(dir, "untranslated_trace.txt"),
                    "=== " + text.Replace("\r", " ").Replace("\n", "\\n") + Environment.NewLine + Environment.StackTrace + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }

        public static int Misses;

        static string BaseDir()
        {
            try
            {
                string dir = Path.GetDirectoryName(typeof(RuText).Assembly.Location);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            catch { }
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        public static string DictPath
        {
            get
            {
                string dir = BaseDir();
                string p = Path.Combine(dir, "Data", "localization_ru.txt");
                if (File.Exists(p)) return p;
                string p2 = Path.Combine(dir, "localization_ru.txt");
                if (File.Exists(p2)) return p2;
                string p3 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "localization_ru.txt");
                return p3;
            }
        }

        static Dictionary<string, string> _words;
        static Dictionary<string, List<KeyValuePair<string, string>>> _prefix;
        const string KeyMarker = "%KEY%";
        static Dictionary<string, KeyValuePair<string, string>> _tpl;
        static Dictionary<string, float> _shrink;
        static Dictionary<string, string> _srcOf;    // russian text -> english source
        sealed class FitKeyComparer : IEqualityComparer<(object Font, string Text, string En)>
        {
            public bool Equals((object Font, string Text, string En) a, (object Font, string Text, string En) b)
            {
                return ReferenceEquals(a.Font, b.Font)
                    && string.Equals(a.Text, b.Text, StringComparison.Ordinal)
                    && string.Equals(a.En, b.En, StringComparison.Ordinal);
            }
            public int GetHashCode((object Font, string Text, string En) k)
            {
                unchecked
                {
                    int h = RuntimeHelpers.GetHashCode(k.Font) * 397;
                    h = (h * 397) ^ (k.Text == null ? 0 : StringComparer.Ordinal.GetHashCode(k.Text));
                    h = (h * 397) ^ (k.En == null ? 0 : StringComparer.Ordinal.GetHashCode(k.En));
                    return h;
                }
            }
        }

        static readonly FitKeyComparer _fitKeyComparer = new FitKeyComparer();
        static Dictionary<(object Font, string Text, string En), float> _fitCache;  // (font, russian text, english source) -> fitted scale
        [ThreadStatic] static string _lastSourceEn;
        public static bool PrefixMatch = true;
        [ThreadStatic] public static bool Raw;
        static float _rawDepth;
        public static bool WordFallback = true;

        static void BuildPrefixIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                if (kv.Key.Length < 12) continue;
                string head = kv.Key.Substring(0, 12);
                if (!idx.TryGetValue(head, out var list)) { list = new List<KeyValuePair<string, string>>(); idx[head] = list; }
                list.Add(kv);
            }
            foreach (var kv in idx) kv.Value.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
            _prefix = idx;
        }

        static string PrefixTranslate(string text)
        {
            var idx = _prefix;
            if (idx == null || text.Length < 13) return null;
            string head = text.Substring(0, 12);
            if (!idx.TryGetValue(head, out var list)) return null;
            foreach (var kv in list)
            {
                if (text.Length <= kv.Key.Length) continue;
                if (!text.StartsWith(kv.Key, StringComparison.Ordinal)) continue;
                char last = kv.Key[kv.Key.Length - 1];
                char next = text[kv.Key.Length];
                if (!(char.IsWhiteSpace(last) || char.IsWhiteSpace(next) || char.IsPunctuation(next) || char.IsPunctuation(last))) continue;
                string tailRes = kv.Value + text.Substring(kv.Key.Length);
                if (HasLatinRun(tailRes, 3)) continue;
                return tailRes;
            }
            return null;
        }

        static void BuildWordIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in map)
            {
                string k = kv.Key.Trim();
                if (k.Length < 2 || k.Length > 60) continue;
                bool okChars = true;
                for (int ci = 0; ci < k.Length; ci++) { char ch = k[ci]; if (!(char.IsLetter(ch) || ch == '\'' || ch == '-' || ch == ' ')) { okChars = false; break; } }
                if (!okChars) continue;
                int words = 1;
                for (int i = 0; i < k.Length; i++) if (k[i] == ' ') words++;
                if (words > 5) continue;
                if (idx.ContainsKey(k)) continue;
                idx[k] = kv.Value;
            }
            _words = idx;
        }

        /// <summary>Remove duplicated spaces and stray spaces before punctuation produced by fragment joining.</summary>
        static string TidySpaces(string s)
        {
            if (s.IndexOf("  ", StringComparison.Ordinal) < 0 && s.IndexOf(" ,", StringComparison.Ordinal) < 0) return s;
            int lead = 0;
            while (lead < s.Length && char.IsWhiteSpace(s[lead])) lead++;
            int trail = 0;
            while (trail < s.Length - lead && char.IsWhiteSpace(s[s.Length - 1 - trail])) trail++;
            var sb = new StringBuilder(s.Length);
            sb.Append(s, 0, lead);
            int last = s.Length - trail;
            for (int i = lead; i < last; i++)
            {
                char c = s[i];
                if (c == ' ')
                {
                    if (sb.Length > lead && sb[sb.Length - 1] == ' ') continue;
                    if (sb.Length > lead && sb[sb.Length - 1] == '\n') continue;
                    if (i + 1 < last && s[i + 1] == ',') continue;
                }
                sb.Append(c);
            }
            sb.Append(s, last, trail);
            return sb.ToString();
        }

        static bool IsAcronymWord(string w)
        {
            if (w.Length == 0 || w.Length > 5) return false;
            for (int i = 0; i < w.Length; i++) if (char.IsLetter(w[i]) && !char.IsUpper(w[i])) return false;
            return true;
        }

        /// <summary>Give a word-by-word translation the capitalisation of its English source.</summary>
        static string FixCase(string src, string tr)
        {
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(tr)) return tr;
            int fi = -1;
            for (int i = 0; i < src.Length; i++) { if (char.IsLetter(src[i])) { fi = i; break; } }
            if (fi < 0) return tr;
            bool upperFirst = char.IsUpper(src[fi]);
            var words = tr.Split(' ');
            var sb = new StringBuilder(tr.Length);
            for (int i = 0; i < words.Length; i++)
            {
                string w = words[i];
                if (i > 0) sb.Append(' ');
                if (w.Length == 0) continue;
                if (IsAcronymWord(w)) { sb.Append(w); continue; }
                char head = w[0];
                if (i == 0 && upperFirst) head = char.ToUpperInvariant(head);
                else if (!(i == 0 && !upperFirst && char.IsUpper(head) && w.Length == 1)) head = char.ToLowerInvariant(head);
                sb.Append(head);
                if (w.Length > 1) sb.Append(w.Substring(1).ToLowerInvariant());
            }
            return sb.ToString();
        }

        /// <summary>Translate a composed string word-wise; returns null when not fully coverable.</summary>
        static string WordFallbackTranslate(string text)
        {
            var idx = _words;
            if (idx == null || text.Length < 3 || text.Length > 400) return null;
            if (IsAssetPath(text)) return null;
            if (text[0] == '[' && text[text.Length - 1] == ']' && text.IndexOf(']') == text.Length - 1) return null;
            var words = new List<string>();
            var seps = new List<string>();
            string prefix = "";
            int pos = 0;
            int firstLetter = 0;
            while (firstLetter < text.Length && !char.IsLetter(text[firstLetter])) firstLetter++;
            prefix = text.Substring(0, firstLetter);
            pos = firstLetter;
            while (pos < text.Length)
            {
                int start = pos;
                while (pos < text.Length && (char.IsLetter(text[pos]) || text[pos] == '\'' || text[pos] == '-')) pos++;
                if (pos == start) { pos++; continue; }
                words.Add(text.Substring(start, pos - start));
                int sepStart = pos;
                while (pos < text.Length && !(char.IsLetter(text[pos]))) pos++;
                seps.Add(pos > sepStart ? text.Substring(sepStart, pos - sepStart) : "");
            }
            if (words.Count == 0) return null;
            var sb = new StringBuilder();
            sb.Append(prefix);
            int matched = 0, kept = 0, i2 = 0;
            while (i2 < words.Count)
            {
                string hit = null; int used = 0;
                for (int n = Math.Min(5, words.Count - i2); n >= 1; n--)
                {
                    var sbKey = new StringBuilder();
                    for (int j = 0; j < n; j++) { if (j > 0) sbKey.Append(' '); sbKey.Append(words[i2 + j]); }
                    string keySrc = sbKey.ToString();
                    if (idx.TryGetValue(keySrc, out var tr)) { hit = FixCase(keySrc, tr); used = n; break; }
                }
                if (hit != null)
                {
                    sb.Append(hit);
                    for (int j = 0; j < used; j++) sb.Append(j + 1 < used + 1 ? seps[i2 + j] : "");
                    matched++; i2 += used;
                }
                else
                {
                    string w = words[i2];
                    bool proper = w.Length > 1 && char.IsUpper(w[0]) && (i2 > 0 || words.Count == 1);
                    bool hasDigit = false;
                    for (int j = 0; j < w.Length; j++) if (char.IsDigit(w[j])) hasDigit = true;
                    if (!proper && !hasDigit && !IsKeepToken(w)) return null;
                    kept++;
                    if (kept > 4) return null;
                    sb.Append(w).Append(seps[i2]); i2++;
                }
            }
            if (matched == 0) return null;
            string res = sb.ToString();
            if (HasLongLatin(res)) return null;
            res = TidySpaces(res);
            return res;
        }

        /// <summary>How much longer than the English source the translation is; used to shrink text that would overflow.</summary>
        static void BuildShrinkIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                string v = kv.Value;
                if (string.IsNullOrEmpty(v)) continue;
                if (v.Length * 5 < kv.Key.Length * 6) continue; // not longer than the source
                if (v.IndexOf('\n') >= 0) continue;            // multi-line blocks wrap on their own
                double k = kv.Key.Length / (v.Length * 1.08);
                if (k >= 0.995) continue;
                if (k < 0.75) k = 0.75;
                float f = (float)((int)(k * 100)) / 100f;
                float cur;
                if (idx.TryGetValue(v, out cur)) { if (f < cur) idx[v] = f; continue; }
                idx[v] = f;
            }
            _shrink = idx;
        }

        /// <summary>Approximate glyph width in em units, used when the real font cannot be measured.</summary>
        static float CharW(char c)
        {
            if (c == ' ' || c == '.' || c == ',' || c == ':' || c == ';' || c == '\'' || c == '|' || c == '!') return 0.30f;
            switch (c)
            {
                case 'i': case 'l': case 'j': case 'I': case '1': return 0.32f;
                case 'f': case 't': case 'r': case '(': case ')': case '[': case ']': case '/': case '\\': case '-': case '"': case '?': return 0.44f;
                case 'm': case 'w': case 'M': case 'W': case 'Ш': case 'Щ': case 'Ж': case 'М': case 'Ф': case 'Ю': case 'Ы': case 'G': case 'O': case 'Q': case 'Д': return 0.90f;
                case 'а': case 'о': case 'е': case 'и': case 'н': case 'п': case 'с': case 'у': case 'к': case 'х': case 'г': case 'в': case 'б': case 'т': case 'р': case 'л': case 'з': case 'д': case 'ч': case 'ц': case 'э': case 'я': case 'ь': case 'ъ': return 0.60f;
                default: return char.IsUpper(c) ? 0.74f : 0.58f;
            }
        }

        static float TextW(string s)
        {
            float w = 0f;
            for (int i = 0; i < s.Length; i++) w += CharW(s[i]);
            return w;
        }

        /// <summary>English source text behind a translation, when the translation is visually wider.</summary>
        static void BuildSrcIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                string v = kv.Value;
                if (v.Length < 4 || string.IsNullOrEmpty(kv.Key)) continue;
                if (v.IndexOf('\n') >= 0 || kv.Key.IndexOf('\n') >= 0) continue;
                if (TextW(v) <= TextW(kv.Key) * 1.04f) continue;
                if (!idx.ContainsKey(v)) idx[v] = kv.Key;
            }
            _srcOf = idx;
            _fitCache = new Dictionary<(object Font, string Text, string En), float>(_fitKeyComparer);
        }

        static double ReadX(object v)
        {
            if (v == null) return 0;
            var t = v.GetType();
            var pr = t.GetProperty("X");
            if (pr != null) return Convert.ToDouble(pr.GetValue(v, null));
            // MonoGame/XNA Vector2 exposes X and Y as public FIELDS, not properties.
            var fi = t.GetField("X");
            if (fi != null) return Convert.ToDouble(fi.GetValue(v));
            return 0;
        }

        static int LineSpacingOf(object font)
        {
            if (font == null) return 0;
            try
            {
                var pr = font.GetType().GetProperty("LineSpacing", BindingFlags.Public | BindingFlags.Instance);
                if (pr != null) return Convert.ToInt32(pr.GetValue(font, null));
            }
            catch { }
            return 0;
        }

        sealed class RefComparer : IEqualityComparer<object>
        {
            public static readonly RefComparer Instance = new RefComparer();
            bool IEqualityComparer<object>.Equals(object a, object b) { return ReferenceEquals(a, b); }
            int IEqualityComparer<object>.GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
        }

        static Type _smType;
        static FieldInfo[] _smFontFields;
        static FieldInfo _smActiveField, _smOverlaysField, _smPopupField;
        static readonly object _fontIdLock = new object();
        static Dictionary<object, string> _fontIds;
        static readonly object _fullFitLock = new object();
        static HashSet<string> _fullFit;
        static HashSet<string> _fullLogged;
        static int _fullWrites;
        static readonly object _fullLogLock = new object();

        static void EnsureScreenManager()
        {
            if (_smType != null) return;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType("CoOpSpRpG.SCREEN_MANAGER", false);
                    if (t != null) { _smType = t; _smFontFields = t.GetFields(BindingFlags.Public | BindingFlags.Static); break; }
                }
            }
            catch { }
        }

        /// <summary>Stable font fingerprint when the font cannot be matched to a SCREEN_MANAGER field.</summary>
        static string FontFingerprint(object font)
        {
            if (font == null) return "null";
            int ls = LineSpacingOf(font);
            int glyphs = -1, tw = 0, th = 0;
            uint hash = 2166136261u;
            try
            {
                var t = font.GetType();
                var gp = t.GetProperty("Glyphs", BindingFlags.Public | BindingFlags.Instance);
                if (gp != null)
                {
                    object gv = gp.GetValue(font, null);
                    var cp = gv == null ? null : gv.GetType().GetProperty("Count");
                    if (cp != null) glyphs = Convert.ToInt32(cp.GetValue(gv, null));
                }
                var tp = t.GetProperty("Texture", BindingFlags.Public | BindingFlags.Instance);
                if (tp != null)
                {
                    object tv = tp.GetValue(font, null);
                    if (tv != null)
                    {
                        var wp = tv.GetType().GetProperty("Width");
                        var hp = tv.GetType().GetProperty("Height");
                        if (wp != null) tw = Convert.ToInt32(wp.GetValue(tv, null));
                        if (hp != null) th = Convert.ToInt32(hp.GetValue(tv, null));
                    }
                }
                var mi = t.GetMethod("MeasureString", new Type[] { typeof(string) });
                if (mi != null)
                {
                    bool prev = Raw; Raw = true;
                    try
                    {
                        string[] probes = { "H", "W", "ii", "\u0448\u0449\u0416", "0" };
                        foreach (var probe in probes)
                        {
                            object mv = mi.Invoke(font, new object[] { probe });
                            int xi = (int)Math.Round(ReadX(mv) * 100.0);
                            hash = (hash ^ (uint)xi) * 16777619u;
                        }
                    }
                    finally { Raw = prev; }
                }
            }
            catch { }
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "ls{0}.g{1}.t{2}x{3}.h{4:x8}", ls, glyphs, tw, th, hash);
        }

        /// <summary>SCREEN_MANAGER field name for the font object (FFTiny, FF16, FFMed, Font1, ...); falls back to a fingerprint.</summary>
        static string FontId(object font)
        {
            if (font == null) return "none";
            lock (_fontIdLock)
            {
                string cached;
                if (_fontIds != null && _fontIds.TryGetValue(font, out cached)) return cached;
            }
            string id = null;
            try
            {
                EnsureScreenManager();
                if (_smFontFields != null)
                {
                    foreach (var f in _smFontFields)
                    {
                        if (f.FieldType == null || f.FieldType.Name != "SpriteFont") continue;
                        if (ReferenceEquals(f.GetValue(null), font)) { id = f.Name; break; }
                    }
                }
            }
            catch { }
            if (id == null) id = "~" + FontFingerprint(font);
            lock (_fontIdLock)
            {
                if (_fontIds == null) _fontIds = new Dictionary<object, string>(RefComparer.Instance);
                _fontIds[font] = id;
            }
            return id;
        }

        static string ScreenContext()
        {
            try
            {
                EnsureScreenManager();
                if (_smType == null) return "?";
                if (_smActiveField == null)
                {
                    _smActiveField = _smType.GetField("ActiveScreen", BindingFlags.Public | BindingFlags.Static);
                    _smOverlaysField = _smType.GetField("overlays", BindingFlags.NonPublic | BindingFlags.Static);
                    _smPopupField = _smType.GetField("_popupOverlay", BindingFlags.NonPublic | BindingFlags.Static);
                }
                string s = "-";
                object active = _smActiveField == null ? null : _smActiveField.GetValue(null);
                if (active != null)
                {
                    var np = active.GetType().GetProperty("Name");
                    if (np != null) s = Convert.ToString(np.GetValue(active, null));
                }
                if (_smOverlaysField != null)
                {
                    var stack = _smOverlaysField.GetValue(null) as System.Collections.IEnumerable;
                    if (stack != null)
                    {
                        string ov = "";
                        foreach (object o in stack)
                        {
                            if (o == null) continue;
                            var np = o.GetType().GetProperty("Name");
                            if (np == null) continue;
                            string n = Convert.ToString(np.GetValue(o, null));
                            if (!string.IsNullOrEmpty(n)) ov += (ov.Length > 0 ? "," : "") + n;
                        }
                        if (ov.Length > 0) s += "/" + ov;
                    }
                }
                if (_smPopupField != null)
                {
                    object pop = _smPopupField.GetValue(null);
                    if (pop != null) s += "+" + pop.GetType().Name;
                }
                return s;
            }
            catch { return "?"; }
        }

#if TEST_RIG
        internal static string TestScreenContext() { return ScreenContext(); }
#endif

        static string CleanLog(string s)
        {
            if (s == null) return "";
            return s.Replace("\t", " ").Replace("\r", " ").Replace("\n", "\\n");
        }

        static readonly string[] _fullFitData = {
            "FF12\tБонус:",
            "FF12\tУпакован",
            "FF12\tВремя зарядки",
            "FF12\tВремя зарядки двигателя",
            "FF12\tВыход",
            "FF12\tГотово",
            "FF12\tГромкость музыки",
            "FF12\tГрузовместимость",
            "FF12\tДальность обзора",
            "FF12\tДальность сенсоров",
            "FF12\tДвигатели",
            "FF12\tДобавить друга",
            "FF12\tДобыча:",
            "FF12\tИнерция",
            "FF12\tИнтенсивность эффекта",
            "FF12\tКол-во реакторов",
            "FF12\tКорабль 1",
            "FF12\tКорабль 2",
            "FF12\tКорабль 3",
            "FF12\tКорабль 4",
            "FF12\tКорабль 5",
            "FF12\tКрейсерская скорость",
            "FF12\tЛаборатория исследований",
            "FF12\tМакс. скорость",
            "FF12\tМасштаб интерфейса",
            "FF12\tНанитные баки",
            "FF12\tОптимальная мощность",
            "FF12\tМощность на оптимуме",
            "FF12\tОтказаться",
            "FF12\tПеренастройка",
            "FF12\tПодключённая ёмкость",
            "FF12\tПодключённые выходы",
            "FF12\tПозвать",
            "FF12\tРазвернуть станцию",
            "FF12\tРазворот на 180 градусов",
            "FF12\tРазрешение полного экрана",
            "FF12\tРасстояние",
            "FF12\tС турелей:",
            "FF12\tСегменты щита",
            "FF12\tСкорость варп-двигателя",
            "FF12\tСписок GPU:",
            "FF12\tСсылка на руководство по GPU Nvidia",
            "FF12\tТелепортироваться на станцию",
            "FF12\tЦелостность",
            "FF12\tЭкипаж",
            "FF12\tЭкипирован",
            "FF12\tЭффект А",
            "FF12\tЭффект Б",
            "FF12reg\tВыгнать игрока",
            "FF12reg\tПокинуть группу",
            "FF14\tБаланс",
            "FF14\tВведите DELETE и подтвердите.",
            "FF14\tВзлом",
            "FF14\tВзять корабль",
            "FF14\tВнимание",
            "FF14\tВозрождение",
            "FF14\tВстать в очередь",
            "FF14\tВыйти всё равно",
            "FF14\tВыйти сейчас",
            "FF14\tВыход",
            "FF14\tДля чего это нужно?",
            "FF14\tЗаписать",
            "FF14\tЗатраты энергии",
            "FF14\tИзм.",
            "FF14\tМодули гранта",
            "FF14\tНовый проект",
            "FF14\tОбслуживание",
            "FF14\tОружие гранта",
            "FF14\tОткрыть Кодекс",
            "FF14\tОтправить",
            "FF14\tПодтверждать?",
            "FF14\tПолученные товары",
            "FF14\tПоследнее сохранение старше минуты:",
            "FF14\tПринять",
            "FF14\tПрофиль гранта",
            "FF14\tРадиаторы",
            "FF14\tСоздайте запись журнала со следующими атрибутами",
            "FF14\tСоздать",
            "FF14\tСорт.",
            "FF14\tСтаты",
            "FF14\tУдалить",
            "FF14\tЭкспорт .flt",
            "FF14\tметка заголовка",
            "FF14\tсделай это",
            "FF16\t-Нажмите [ПРОБЕЛ], чтобы продолжить-",
            "FF16\tВведите имя",
            "FF16\tВики",
            "FF16\tВозрождение",
            "FF16\tВыбранное исследование",
            "FF16\tВыжить",
            "FF16\tВыйти",
            "FF16\tВыход",
            "FF16\tЗагрузить",
            "FF16\tЗагрузить игру",
            "FF16\tЗаписать",
            "FF16\tНабор для настройки",
            "FF16\tНовый мир",
            "FF16\tОпубликовать",
            "FF16\tОтмена",
            "FF16\tСвобода",
            "FF16\tПодключиться",
            "FF16\tПодтвердить удаление",
            "FF16\tПоследняя волна:",
            "FF16\tПотрачено:",
            "FF16\tПринять",
            "FF16\tПродолжить",
            "FF16\tРедактор корабля",
            "FF16\tРезультаты забега \"Испытание\"",
            "FF16\tСледующая награда:",
            "FF16\tСледующий ранг:",
            "FF16\tСохранить игру",
            "FF16\tУдалить",
            "FF20\tВыбрать",
            "FF20\tВыбор",
            "FF20\tВыход",
            "FF20\tПодтвердить удаление",
            "FF20\tОК и выйти",
            "FF20\tПринять",
            "FF46\tАрена",
            "FF46\tДоп.",
            "FF46\tКампания",
            "FF46\tНастройки",
            "FF46\tПодключиться",
            "FFMed\tSSC",
            "FFMed\tБыстрое сохр.",
            "FFMed\tВернуться домой",
            "FFMed\tВозрождение",
            "FFMed\tВступить в бой",
            "FFMed\tВыберите каталог",
            "FFMed\tВыбрать",
            "FFMed\tВыйти",
            "FFMed\tВыход",
            "FFMed\tДалее",
            "FFMed\tЗагрузить",
            "FFMed\tЗагрузить мод",
            "FFMed\tЗаписать",
            "FFMed\tЗапомнить пути",
            "FFMed\tЗеркало",
            "FFMed\tИгрок",
            "FFMed\tКонструктор",
            "FFMed\tКупить",
            "FFMed\tНазад",
            "FFMed\tНастройки",
            "FFMed\tНовая игра",
            "FFMed\tНовый корабль",
            "FFMed\tНовый слот",
            "FFMed\tОТМЕНА",
            "FFMed\tОбломок",
            "FFMed\tОткрыть",
            "FFMed\tОтмена",
            "FFMed\tОтмена/Выход",
            "FFMed\tПереместиться в локацию",
            "FFMed\tПират",
            "FFMed\tПосетите вики",
            "FFMed\tИзменить проект",
            "FFMed\tПринять",
            "FFMed\tПродолжить",
            "FFMed\tПрофили",
            "FFMed\tСброс",
            "FFMed\tПоказ мощности",
            "FFMed\tСоглашение",
            "FFMed\tСоздать",
            "FFMed\tСоздать копию",
            "FFMed\tСоздать флот",
            "FFMed\tСохр. и выйти",
            "FFMed\tСохранить",
            "FFMed\tСохранить и выйти",
            "FFMed\tСочетания клавиш",
            "FFMed\tТест корабля",
            "FFMed\tТрансфер",
            "FFMed\tУДАЛИТЬ",
            "FFMed\tУЙТИ",
            "FFMed\tУдалить",
            "FFMed\tФрилансер",
            "FFMed\tЭкспорт на диск",
            "Font1\tВведите имя",
            "MedFont\tУкажите маршрут",
            "MedFont\tЗелёный: финиш",
            "MedFont\tКрасный: отключено",
            "MedFont\tСиний: старт",
            "FF20\tВидео",
            "FF20\tГеймплей",
            "FF20\tАудио",
            "FF20\tОК",
            "FF20\tЗакрыть",
            "FF16\tРежим экрана",
            "FF16\tКачество освещения",
            "FF16\tКачество фона",
            "FF16\tПостобработка",
            "FF16\tКамера",
            "FF16\tЗакрыть",
            "FF16\tПрименить",
            "FF12\tПолный экран",
            "FF12\tБез рамки",
            "FF12\tОконный",
            "FF12\tПолный",
            "FF12\tОграниченный",
            "FF12\tНизкий",
            "FF12\tВысокий",
            "FF12\tОбычный",
            "FF12\tСветовые лучи",
            "FF12\tHDR-свечение",
            "FF12\tFXAA",
            "FF12\tПоказать UI",
            "FF12\tРежим одной руки",
            "FF12\tЧисла урона",
            "FF12\tКурсор ОС",
            "FF12\tАвтостыковка",
            "FF12\tПомощь при повороте",
            "FF12\tДополнительный зум",
            "FF12\tСвободная",
            "FF12\tПо центру",
            "FF12\tРазрешение окна",
            "FF12\tОбщая громкость",
            "FF12\tМинимальная дистанция",
            "FF12\tAlt+Enter - полный экран",
            "FF12\tПрименить",
            "FF12\tЗакрыть",
            "FF12\tПрименить и выйти",
            "FF14\tПрименить",
            "FF14\tЗакрыть",
            "FFMed\tПрименить",
            "FFMed\tЗакрыть",
            "Font1\tПоднять/ускорить корабль",
            "Font1\tДвигаться влево",
            "Font1\tДвигаться вправо",
            "Font1\tСпуститься/замедлить корабль",
            "Font1\tАктивировать",
            "Font1\tПрименить предмет (экипаж)",
            "Font1\tПоказать сведения + агрессию",
            "Font1\tКомандовать экипажем",
            "Font1\tОткрыть инвентарь",
            "Font1\tРежим прицеливания (экипаж)",
            "Font1\tРежим прицеливания (корабль)",
            "Font1\tОгонь из основного оружия",
            "Font1\tВыстрел лучом",
            "Font1\tЗапуск ракет",
            "Font1\tне используется",
            "Font1\tПереключить маршевый двигатель",
            "Font1\tПереключить режим стыковки",
            "Font1\tОтстыковать",
            "Font1\tСтыковка",
            "Font1\tПереключить грузозаборник",
            "Font1\tОткрыть карту",
            "Font1\tПриблизить",
            "Font1\tОтдалить",
            "Font1\tБыстрое сохранение",
            "Font1\tСистемный слот 1",
            "Font1\tСистемный слот 2",
            "Font1\tСистемный слот 3",
            "Font1\tСистемный слот 4",
            "Font1\tСистемный слот 5",
            "Font1\tЗакрыть консоль",
            "Font1\tОткрыть исследования",
            "Font1\tПереключить залповый огонь",
            "Font1\tПереключить экономию боеприпасов",
            "Font1\tПереключить интерфейс",
            "Font1\tПерезарядить турели",
            "Font1\tОткрыть мастерство пилота",
            "Font1\tПереключить маршрут 1",
            "Font1\tПереключить маршрут 2",
            "Font1\tПереключить маршрут 3",
            "Font1\tПереключить маршрут 4",
            "Font1\tПереключить маршрут 5",
            "Font1\tПереключить маршрут 6",
            "Font1\tПереключить маршрут 7",
            "Font1\tПереключить маршрут 8",
            "Font1\tЗахватить цель",
            "Font1\tСмещаться влево",
            "Font1\tСмещаться вправо",
            "Font1\tЗаблокировать камеру на цели",
            "Font1\tПо боевым постам",
            "Font1\tВызвать на связь",
            "Font1\tРазделить стек",
            "Font1\tПристыковаться в ангаре",
            "FF12\tПоднять/ускорить корабль",
            "FF12\tДвигаться влево",
            "FF12\tДвигаться вправо",
            "FF12\tСпуститься/замедлить корабль",
            "FF12\tАктивировать",
            "FF12\tПрименить предмет (экипаж)",
            "FF12\tМодификатор команд экипажа + MB1",
            "FF12\tКомандовать экипажем",
            "FF12\tОткрыть инвентарь",
            "FF12\tРежим прицеливания (экипаж)",
            "FF12\tРежим прицеливания (корабль)",
            "FF12\tСтрелять из основного оружия (корабль)",
            "FF12\tПереключить режим огня",
            "FF12\tЗапуск ракет",
            "FF12\tПереключить режим развертывания",
            "FF12\tПереключить маршевый двигатель",
            "FF12\tПереключить режим стыковки",
            "FF12\tОтстыковать",
            "FF12\tСтыковка",
            "FF12\tПереключить грузозаборник",
            "FF12\tОткрыть карту",
            "FF12\tПриблизить",
            "FF12\tОтдалить",
            "FF12\tБыстрое сохранение",
            "FF12\tСистемный слот 1",
            "FF12\tСистемный слот 2",
            "FF12\tСистемный слот 3",
            "FF12\tСистемный слот 4",
            "FF12\tСистемный слот 5",
            "FF12\tЗакрыть консоль",
            "FF12\tОткрыть исследования",
            "FF12\tПереключить залповый огонь",
            "FF12\tПереключить экономию боеприпасов",
            "FF12\tПереключить интерфейс",
            "FF12\tПерезарядить турели",
            "FF12\tОткрыть мастерство пилота",
            "FF12\tПереключить маршрут 1",
            "FF12\tПереключить маршрут 2",
            "FF12\tПереключить маршрут 3",
            "FF12\tПереключить маршрут 4",
            "FF12\tПереключить маршрут 5",
            "FF12\tПереключить маршрут 6",
            "FF12\tПереключить маршрут 7",
            "FF12\tПереключить маршрут 8",
            "FF12\tЗахватить цель",
            "FF12\tСмещаться влево",
            "FF12\tСмещаться вправо",
            "FF12\tЗаблокировать камеру на цели",
        };

        /// <summary>Full-height fit overrides, keyed by exact SCREEN_MANAGER font id and displayed Russian text.
        /// They are generated from the whole-game static audit and only contain labels that fit their real regions.</summary>
        static bool IsFullHeight(object font, string ru)
        {
            if (font == null || string.IsNullOrEmpty(ru)) return false;
            try
            {
                var set = _fullFit;
                if (set == null)
                {
                    lock (_fullFitLock)
                    {
                        if (_fullFit == null)
                        {
                            var built = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var line in _fullFitData)
                            {
                                int tab = line.IndexOf('\t');
                                if (tab > 0) built.Add(line);
                            }
                            _fullFit = built;
                        }
                        set = _fullFit;
                    }
                }
                return set.Contains(FontId(font) + "\t" + ru);
            }
            catch { return false; }
        }

        static void LogFull(object font, string en, string ru)
        {
            if (!DebugHits) return;
            try
            {
                string fid = FontId(font);
                string key = fid + "\u0001" + (ru ?? "");
                lock (_fullLogLock)
                {
                    if (_fullLogged == null) _fullLogged = new HashSet<string>(StringComparer.Ordinal);
                    if (_fullWrites >= 4000 || !_fullLogged.Add(key)) return;
                    _fullWrites++;
                    string line = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0}\t{1}\t{2}\t=>\t{3}\r\n", fid, CleanLog(ScreenContext()), CleanLog(en ?? "?"), CleanLog(ru ?? ""));
                    File.AppendAllText(Path.Combine(LogDir(), "fit_full_report.txt"), line, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        static readonly object _fitLogLock = new object();
        static HashSet<string> _fitLogged;
        static int _fitWrites;

        /// <summary>Records every string that had to be shrunk, so overflowing labels can be found without screenshots.
        /// Columns: raw, applied, floor, font id, screen, [OVER ]english, =>, russian.</summary>
        static void LogFit(object font, string en, string ru, float raw, float applied, float floor)
        {
            if (!DebugHits) return;
            try
            {
                string fid;
                try { fid = FontId(font); } catch { fid = "?"; }
                string screen;
                try { screen = ScreenContext(); } catch { screen = "?"; }
                string key = fid + "\u0001" + (en ?? "?") + "\u0001" + (ru ?? "");
                lock (_fitLogLock)
                {
                    if (_fitLogged == null) _fitLogged = new HashSet<string>(StringComparer.Ordinal);
                    if (_fitLogged.Count >= 8000 || _fitWrites >= 8000) return;
                    if (!_fitLogged.Add(key)) return;
                    _fitWrites++;
                    string dir = LogDir();
                    string line = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0:0.00}\t{1:0.00}\t{2:0.00}\t{3}\t{4}\t{5}\t=>\t{6}\r\n", raw, applied, floor, fid, CleanLog(screen),
                        (raw < floor ? "OVER " : "") + CleanLog(en ?? "?"), CleanLog((ru ?? "").Replace("\r", " ").Replace("\n", "\\n")));
                    File.AppendAllText(Path.Combine(dir, "fit_report.txt"), line, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        /// <summary>How much a translation must be scaled down so it takes the same width as the English original.</summary>
        static float FitFactor(object font, string text, string srcEn)
        {
            string gatedEn;
            var src = _srcOf;
            if (src == null || !src.TryGetValue(text, out gatedEn)) return 1f;
            string en = string.IsNullOrEmpty(srcEn) ? gatedEn : srcEn;
            var cache = _fitCache;
            var key = (font, text, en);
            if (cache != null)
            {
                float hit;
                if (cache.TryGetValue(key, out hit)) return hit;
            }
            if (IsFullHeight(font, text))
            {
                LogFull(font, en, text);
                if (cache != null && cache.Count < 40000) { try { cache[key] = 1f; } catch { } }
                return 1f;
            }
            float k = 1f;
            bool done = false;
            try
            {
                var mi = font == null ? null : font.GetType().GetMethod("MeasureString", new Type[] { typeof(string) });
                if (mi != null)
                {
                    bool prev = Raw;
                    Raw = true;
                    object wEn;
                    object wRu;
                    try
                    {
                        wEn = mi.Invoke(font, new object[] { en });
                        wRu = mi.Invoke(font, new object[] { text });
                    }
                    finally { Raw = prev; }
                    double a = ReadX(wEn), b = ReadX(wRu);
                    if (b > 0.01 && a > 0.01) { k = (float)(a / b); done = true; }
                }
            }
            catch { }
            if (!done)
            {
                float a = TextW(en), b = TextW(text);
                if (b > 0.01f) k = a / b;
            }
            float raw = k;
            if (k > 1f) k = 1f;
            // Short labels are drawn on one line, so they may shrink a lot; long prose wraps and needs only a nudge.
            float floor = text.Length <= 12 ? 0.82f : (text.Length <= 40 ? 0.72f : 0.90f);
            // A few compact menu buttons have room for full-height text at Tektur w75.
            // Only apply this to the exact font/spacing those buttons use.  RootMenu keeps its
            // original button widths: Survival/Sandbox/Select/Load World use concise wording
            // (as the PT-BR reference mod does) instead of shrinking the font inconsistently.
            bool full = false;
            int ls = LineSpacingOf(font);
            // The native small bitmap faces (line spacing 15-23: FFTiny, FF10,
            // FF12/Reg, LCDFont, Font1, FF14/Reg, FFMed) are already tiny. The old
            // floors 0.72-0.85 made their Russian labels and hotkey hints nearly
            // illegible. Keep them within 5% of the native height; only long lines
            // may shrink by that small amount to stay inside the English footprint.
            // Forgotten16 may shrink by at most 10%: at 0.82-0.72 its captions and
            // tutorial lines looked noticeably smaller than the small-font captions.
            // Short labels in fitting also use concise wording where full width overflows.
            if (ls > 0 && ls <= 23) floor = Math.Max(floor, 0.95f);
            else if (ls == 25) floor = Math.Max(floor, 0.90f);
            if (ls == 25) full = en == "Survival" || en == "Sandbox" || en == "Edit Ship" || en == "Delete" || en == "New World" || en == "Wiki" || en == "Upload flotila" || en == "Enter name" || en == "Accept" || en == "Cancel";
            else if (ls == 32) full = en == "Select" || en == "Exit";
            else if (ls == 73) full = en == "Campaign" || en == "Arena" || en == "Settings" || en == "Extra";
            if (en == "Enter name") full = true;
            if (full) k = 1f;
            else if (k < floor) k = floor;
            if (raw < 0.995f) LogFit(font, en, text, raw, k, floor);
            if (cache != null && cache.Count < 40000) { try { cache[key] = k; } catch { } }
            return k;
        }

#if TEST_RIG
        // Test-only telemetry: the full UI suite checks that the legibility floors hold on real draws.
        static readonly object _testFitLock = new object();
        static long _testSmallDraws, _testSmallShrunk, _testFf16Draws, _testFf16Shrunk, _testFitViolations;
        static float _testSmallMin = 1f, _testFf16Min = 1f;
        static void TestNoteFit(int ls, float k)
        {
            if (ls <= 0) return;
            bool small = ls <= 23;
            if (!small && ls != 25) return;
            float limit = small ? 0.95f : 0.90f;
            lock (_testFitLock)
            {
                if (small)
                {
                    _testSmallDraws++;
                    if (k < 0.999f) _testSmallShrunk++;
                    if (k < _testSmallMin) _testSmallMin = k;
                }
                else
                {
                    _testFf16Draws++;
                    if (k < 0.999f) _testFf16Shrunk++;
                    if (k < _testFf16Min) _testFf16Min = k;
                }
                if (k < limit - 0.0001f) _testFitViolations++;
            }
        }
        public static string TestFitHealth()
        {
            lock (_testFitLock)
            {
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "OK small_draws={0} small_shrunk={1} small_min={2:0.000} ff16_draws={3} ff16_shrunk={4} ff16_min={5:0.000} violations={6}",
                    _testSmallDraws, _testSmallShrunk, _testSmallMin, _testFf16Draws, _testFf16Shrunk, _testFf16Min, _testFitViolations);
            }
        }
#endif

        /// <summary>Draw scale for a translated string: text longer than the English original is drawn smaller so it keeps its footprint.</summary>
        public static float ScaleFor(object font, string text, float scale)
        {
            _draws++;
            if (DebugHits && (_draws % 3000) == 0) Beat("draws=" + _draws + " hits=" + Hits + " misses=" + Misses);
            if (_depth > 32) return scale;
            if (string.IsNullOrEmpty(text) || scale <= 0f) return scale;
            float k;
            try { k = FitFactor(font, text, _lastSourceEn); } catch { return scale; }
#if TEST_RIG
            try { TestNoteFit(LineSpacingOf(font), k); } catch { }
#endif
            if (k >= 0.999f) return scale;
            return scale * k;
        }

        public static float ScaleFor(string text, float scale)
        {
            return ScaleFor(null, text, scale);
        }

        static string Squeeze(string s)
        {
            var sb = new StringBuilder(s.Length);
            bool space = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { space = true; continue; }
                if (space) { sb.Append(' '); space = false; }
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString().Replace(" ", "");
        }


        // ---- fragment splicing: dialogues are assembled from dictionary fragments plus numbers ----
        static Dictionary<string, List<KeyValuePair<string, string>>> _frag;
        static readonly object _spliceLock = new object();
        static HashSet<string> _spliceLogged;
        static int _spliceWrites;

        static void BuildFragmentIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                string k = kv.Key;
                if (k.Length < 5 || kv.Value.Length == 0) continue;
                if (k.IndexOf('\n') >= 0) continue;
                string head = k.Substring(0, Math.Min(6, k.Length));
                List<KeyValuePair<string, string>> list;
                if (!idx.TryGetValue(head, out list)) { list = new List<KeyValuePair<string, string>>(); idx[head] = list; }
                list.Add(kv);
            }
            foreach (var kv in idx) kv.Value.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
            _frag = idx;
        }

        /// <summary>Translates a runtime-composed sentence out of known dictionary fragments, keeping numbers and punctuation.</summary>
        static string SpliceTranslate(string text)
        {
            var idx = _frag;
            if (idx == null || idx.Count == 0 || text.Length < 12) return null;
            var sb = new StringBuilder(text.Length + 16);
            int i = 0, matched = 0;
            while (i < text.Length)
            {
                int rem = text.Length - i;
                KeyValuePair<string, string> best = default(KeyValuePair<string, string>);
                bool found = false;
                for (int hl = 6; hl >= 4 && !found; hl--)
                {
                    if (rem < hl) continue;
                    List<KeyValuePair<string, string>> list;
                    if (!idx.TryGetValue(text.Substring(i, hl), out list)) continue;
                    for (int n = 0; n < list.Count && n < 600; n++)
                    {
                        var kv = list[n];
                        if (kv.Key.Length > rem) continue;
                        if (string.CompareOrdinal(text, i, kv.Key, 0, kv.Key.Length) == 0)
                        {
                            if (!WordBounded(text, i, kv.Key.Length)) continue;
                            best = kv; found = true; break;
                        }
                    }
                }
                if (found)
                {
                    string key = best.Key, val = best.Value;
                    bool leadWs = key.Length > 0 && char.IsWhiteSpace(key[0]);
                    bool trailWs = key.Length > 0 && char.IsWhiteSpace(key[key.Length - 1]);
                    if (leadWs && sb.Length > 0 && !char.IsWhiteSpace(sb[sb.Length - 1]) && (val.Length == 0 || !char.IsWhiteSpace(val[0]))) val = " " + val;
                    int after = i + key.Length;
                    bool nextIsPunct = after < text.Length && ".,!?;:)]}".IndexOf(text[after]) >= 0;
                    if (!nextIsPunct && after >= text.Length) nextIsPunct = false;
                    if (trailWs && !nextIsPunct && (val.Length == 0 || !char.IsWhiteSpace(val[val.Length - 1]))) val = val + " ";
                    if (nextIsPunct) val = val.TrimEnd();
                    if (sb.Length > 0 && val.Length > 0 && char.IsWhiteSpace(val[0]) && ".,!?;:".IndexOf(sb[sb.Length - 1]) >= 0) val = val.TrimStart();
                    sb.Append(val);
                    matched += key.Length;
                    i += key.Length;
                }
                else { sb.Append(text[i]); i++; }
            }
            float coverage = (float)matched / (float)Math.Max(1, text.Length);
            if (coverage < 0.55f) return null;
            string res = sb.ToString();
            if (res == text) return null;
            if (HasMixedWord(res)) return null;
            if (HasLatinRun(res, 2)) return null;
            if (text.IndexOf("Math.", StringComparison.Ordinal) >= 0 && res.IndexOf("Math.", StringComparison.Ordinal) < 0) return null;
            if (text.IndexOf("if(", StringComparison.Ordinal) >= 0 && res.IndexOf("if(", StringComparison.Ordinal) < 0) return null;
            if (!DebugHits) return res;
            try
            {
                lock (_spliceLock)
                {
                    if (_spliceLogged == null) _spliceLogged = new HashSet<string>(StringComparer.Ordinal);
                    if (_spliceWrites < 2000 && _spliceLogged.Add(text))
                    {
                        _spliceWrites++;
                        string dir = LogDir();
                        try { Directory.CreateDirectory(dir); } catch { }
                        File.AppendAllText(Path.Combine(dir, "splice_report.txt"),
                            string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.00}\t{1}\t=>\t{2}\r\n", coverage,
                                text.Replace("\r", " ").Replace("\n", "\\n"), res.Replace("\r", " ").Replace("\n", "\\n")),
                            new UTF8Encoding(false));
                    }
                }
            }
            catch { }
            return res;
        }

        // ---- key badges: the game writes "[MB 1]", "[Space]" style hints ----
        static readonly Dictionary<string, string> _badge = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "space", "Пробел" }, { "spacebar", "Пробел" }, { "enter", "Enter" }, { "escape", "Esc" },
            { "tab", "Tab" }, { "backspace", "Backspace" }, { "leftshift", "Shift" }, { "rightshift", "Shift" },
            { "leftcontrol", "Ctrl" }, { "rightcontrol", "Ctrl" }, { "leftalt", "Alt" }, { "rightalt", "Alt" },
            { "up", "Вверх" }, { "down", "Вниз" }, { "left", "Влево" }, { "right", "Вправо" },
            { "pageup", "PgUp" }, { "pagedown", "PgDn" }, { "insert", "Ins" }, { "delete", "Del" },
            { "home", "Home" }, { "end", "End" }, { "capslock", "CapsLock" }, { "printscreen", "PrtSc" },
            { "none", "-" }, { "d0", "0" }, { "d1", "1" }, { "d2", "2" }, { "d3", "3" }, { "d4", "4" },
            { "d5", "5" }, { "d6", "6" }, { "d7", "7" }, { "d8", "8" }, { "d9", "9" },
            { "numpad0", "Num0" }, { "numpad1", "Num1" }, { "numpad2", "Num2" }, { "numpad3", "Num3" },
            { "numpad4", "Num4" }, { "numpad5", "Num5" }, { "numpad6", "Num6" }, { "numpad7", "Num7" },
            { "numpad8", "Num8" }, { "numpad9", "Num9" }, { "oemcomma", "," }, { "oemperiod", "." },
            { "oemquestion", "/" }, { "oemminus", "-" }, { "oemplus", "=" }, { "oemsemicolon", ";" },
            { "oemtilde", "~" }, { "oemopenbrackets", "[" }, { "oemclosebrackets", "]" },
            { "oemquotes", "'" }, { "oempipeline", "\\" }, { "return", "Enter" }, { "back", "Backspace" },
            { "apps", "Menu" }, { "lwin", "Win" }, { "rwin", "Win" }, { "f1", "F1" }, { "f2", "F2" },
            { "f3", "F3" }, { "f4", "F4" }, { "f5", "F5" }, { "f6", "F6" }, { "f7", "F7" }, { "f8", "F8" },
            { "f9", "F9" }, { "f10", "F10" }, { "f11", "F11" }, { "f12", "F12" },
        };
        static readonly string[] _mouseBadges = { "", "ЛКМ", "ПКМ", "СКМ", "МБ4", "МБ5", "МБ6" };

        /// <summary>Resolves the inside of a key badge, e.g. "MB 1" -> "ЛКМ".</summary>
        static string BadgeInner(string inner)
        {
            if (inner == null) return null;
            inner = inner.Trim();
            if (inner.Length == 0) return null;
            if (inner.IndexOf('+') >= 0)
            {
                var parts = inner.Split('+');
                var outs = new List<string>();
                foreach (var raw in parts)
                {
                    string sub = BadgeInner(raw);
                    if (sub == null) return null;
                    outs.Add(sub);
                }
                return string.Join(" + ", outs.ToArray());
            }
            if (inner.Length > 24) return null;
            string digits = "";
            int letterEnd = inner.Length;
            for (int i = inner.Length - 1; i >= 0; i--)
            {
                char c = inner[i];
                if (c >= '0' && c <= '9') { digits = c + digits; letterEnd = i; }
                else if (c == ' ' || c == '\t') { }
                else break;
            }
            string word = inner.Substring(0, letterEnd).Trim();
            string rep = null;
            if (digits.Length > 0)
            {
                if (string.Equals(word, "numpad", StringComparison.OrdinalIgnoreCase) || string.Equals(word, "num", StringComparison.OrdinalIgnoreCase)) rep = "Num" + digits;
                else if (string.Equals(word, "d", StringComparison.OrdinalIgnoreCase)) rep = digits;
                else if (word.Length == 0) rep = digits;
            }
            if (rep == null && digits.Length > 0 && (string.Equals(word, "MB", StringComparison.OrdinalIgnoreCase) || word == "МБ" || word == "мб"))
            {
                int n;
                if (int.TryParse(digits, out n) && n > 0 && n < _mouseBadges.Length) rep = _mouseBadges[n];
            }
            if (rep == null) _badge.TryGetValue(word.ToLowerInvariant(), out rep);
            return rep;
        }

        /// <summary>Rewrites every "[MB 5]" / "[Space]" badge inside an already translated line.</summary>
        static string ReplaceBadges(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('[') < 0) return s;
            int open = s.IndexOf('[');
            if (open < 0 || s.IndexOf(']', open) < 0) return s;
            var sb = new StringBuilder(s.Length + 8);
            int i = 0;
            while (i < s.Length)
            {
                if (s[i] != '[') { sb.Append(s[i]); i++; continue; }
                int close = -1;
                for (int j = i + 1; j < s.Length && j - i <= 26; j++) if (s[j] == ']') { close = j; break; }
                if (close < 0) { sb.Append(s[i]); i++; continue; }
                string rep = null;
                try { rep = BadgeInner(s.Substring(i + 1, close - i - 1)); } catch { }
                if (rep == null) { sb.Append(s[i]); i++; continue; }
                if (IsBareKeyChar(rep)) sb.Append(rep);
                else sb.Append('[').Append(rep).Append(']');
                i = close + 1;
            }
            return sb.ToString();
        }

        /// <summary>"[MB 1]" -> "[ЛКМ]", "[Space]" -> "[Пробел]".</summary>
        static string BadgeTranslate(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int open = text.IndexOf('[');
            if (open < 0) return null;
            int close = text.IndexOf(']', open + 1);
            if (close != text.Length - 1) return null;
            if (close - open - 1 <= 0 || close - open - 1 > 30) return null;
            string inner = text.Substring(open + 1, close - open - 1).Trim();
            if (inner.Length == 0) return null;
            string rep = null;
            try { rep = BadgeInner(inner); } catch { }
            if (rep == null || rep.Length == 0) return null;
            string prefix = text.Substring(0, open);
            if (prefix.Trim().Length > 0)
            {
                string pt = null;
                try { pt = SegmentTranslate(prefix); } catch { }
                if (pt == null) return null;
                prefix = pt;
            }
            if (IsBareKeyChar(rep)) return prefix + rep;
            return prefix + "[" + rep + "]";
        }


        /// <summary>Punctuation keys ("," "[") are shown as themselves, without a second pair of brackets.</summary>
        static bool IsBareKeyChar(string rep)
        {
            return rep != null && rep.Length == 1 && (rep[0] == '[' || rep[0] == ']');
        }

        /// <summary>Game concatenates fragments ("Items in cargo: " + value): keep the key's edge spaces.</summary>
        /// <summary>Force the source string's edge whitespace (spaces, tabs, newlines) onto a translation,
        /// because the game concatenates fragments ("… and " + key) and a lost space glues words together.</summary>
        static string MirrorEdges(string key, string val)
        {
            if (string.IsNullOrEmpty(val) || string.IsNullOrEmpty(key)) return val;
            int kLead = 0;
            while (kLead < key.Length && char.IsWhiteSpace(key[kLead])) kLead++;
            int kTail = 0;
            while (kTail < key.Length - kLead && char.IsWhiteSpace(key[key.Length - 1 - kTail])) kTail++;
            if (kLead == 0 && kTail == 0) return val;
            int vLead = 0;
            while (vLead < val.Length && char.IsWhiteSpace(val[vLead])) vLead++;
            int vTail = 0;
            while (vTail < val.Length - vLead && char.IsWhiteSpace(val[val.Length - 1 - vTail])) vTail++;
            string core = val.Substring(vLead, val.Length - vLead - vTail);
            if (core.Length == 0) return val;
            return key.Substring(0, kLead) + core + (kTail > 0 ? key.Substring(key.Length - kTail) : "");
        }

        static readonly string[][] _unitMap = new string[][]
        {
            new string[] { "m/s", "м/с" }, new string[] { "km/s", "км/с" }, new string[] { "km", "км" },
            new string[] { "mm", "мм" }, new string[] { "cm", "см" }, new string[] { "kg", "кг" },
            new string[] { "/m/s", " м/с" }, new string[] { "/km/s", " км/с" }, new string[] { "/s", "/с" },
            new string[] { "energy/s", "энергии/с" }, new string[] { "g", "г" }, new string[] { "h", "ч" },
            new string[] { "d", "д" }, new string[] { "k", "к" }, new string[] { "m", "м" },
            new string[] { "t", "т" }, new string[] { "s", "с" }
        };

        /// <summary>"700 m" -> "700 м": number + lowercase unit only, otherwise null.</summary>
        static string UnitTranslate(string text)
        {
            int n = text.Length;
            if (n < 2 || n > 24) return null;
            int i = 0;
            while (i < n && char.IsWhiteSpace(text[i])) i++;
            bool digit = false;
            int lastDigit = -1;
            while (i < n)
            {
                char c = text[i];
                if (char.IsDigit(c)) { digit = true; lastDigit = i; i++; continue; }
                if (c == ',' || c == '.' || c == ' ' || c == '\u00A0' || c == '\u202F') { i++; continue; }
                break;
            }
            if (!digit) return null;
            int uStart = i;
            while (uStart < n && text[uStart] == ' ') uStart++;
            bool slashUnit = uStart < n && text[uStart] == '/';   // "20/s": без пробела, но косую черту переводим
            // Attached units ("30m", "3s", "700m/s", "12k") are translated only when the unit
            // is present in _unitMap, so ordinary words after a number stay untouched.
            int uEnd = uStart;
            while (uEnd < n && char.IsLetter(text[uEnd])) uEnd++;
            if (uEnd == uStart && !slashUnit) return null;
            while (uEnd < n && text[uEnd] == '/') { uEnd++; while (uEnd < n && char.IsLetter(text[uEnd])) uEnd++; }
            string unit = text.Substring(uStart, uEnd - uStart);
            string ru = null;
            for (int k = 0; k < _unitMap.Length; k++) if (_unitMap[k][0] == unit) { ru = _unitMap[k][1]; break; }
            if (ru == null) return null;
            int tailStart = uEnd;
            int t = uEnd;
            while (t < n && char.IsWhiteSpace(text[t])) t++;
            if (t != n) return null;                        // после единицы только пробелы
            return text.Substring(0, uStart) + ru + text.Substring(tailStart, n - tailStart);
        }

        /// <summary>Map debug overlay: labels with dynamic coordinates ("Pos: x= -12,5\ny=...", "Biome ID: {R:...}", "Grid: x= ...").</summary>
        static string MapDebugTranslate(string text)
        {
            if (string.IsNullOrEmpty(text) || HasCyrillic(text)) return null;
            if (text.StartsWith("Pos: x= ", StringComparison.Ordinal)) return "Позиция: x= " + text.Substring(8);
            if (text.StartsWith("Pos: x=", StringComparison.Ordinal)) return "Позиция: x=" + text.Substring(7);
            if (text.StartsWith("Biome ID: ", StringComparison.Ordinal)) return "ID биома: " + text.Substring(10);
            if (text.StartsWith("Grid: x= ", StringComparison.Ordinal)) return "Сетка: x= " + text.Substring(9);
            if (text.StartsWith("Grid: x=", StringComparison.Ordinal)) return "Сетка: x=" + text.Substring(8);
            return null;
        }

        static void BuildTemplateIndex(Dictionary<string, string> map)
        {
            var idx = new Dictionary<string, KeyValuePair<string, string>>(StringComparer.Ordinal);
            foreach (var kv in map)
            {
                if (kv.Key.IndexOf(KeyMarker, StringComparison.Ordinal) < 0) continue;
                string k = Squeeze(kv.Key);
                if (k.Length == 0 || idx.ContainsKey(k)) continue;
                idx[k] = kv;
            }
            _tpl = idx;
        }

        /// <summary>Short function words that fill the gaps between key badges ("Press [X] or [Y]").</summary>
        static readonly Dictionary<string, string> _funcWords = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "or", "или" }, { "and", "и" }, { "with", "с" }, { "on", "на" }, { "at", "в" }, { "but", "но" },
            { "if", "если" }, { "when", "когда" }, { "while", "пока" }, { "after", "после" }, { "before", "до" },
            { "during", "во время" }, { "into", "в" }, { "over", "над" }, { "under", "под" }, { "per", "за" },
            { "than", "чем" }, { "each", "каждый" }, { "every", "каждый" }, { "any", "любой" }, { "most", "большинство" },
            { "only", "только" }, { "also", "также" }, { "just", "просто" }, { "still", "всё ещё" }, { "both", "оба" },
            { "then", "затем" }, { "not", "не" }, { "can", "можно" }, { "in", "в" }, { "for", "для" }, { "by", "с" },
            { "as", "как" }, { "so", "так" }, { "no", "нет" }, { "yes", "да" }, { "from", "из" }, { "your", "ваш" },
            { "you", "вы" }, { "of", "из" }, { "to", "чтобы" }
        };

        /// <summary>Rebuilds a run made only of function words; null when it holds content words.</summary>
        static string TranslateFunctionRun(string seg)
        {
            var words = new List<string>();
            var seps = new List<string>();
            int i = 0, letterStart = -1;
            string prefix = "";
            while (i < seg.Length && !char.IsLetter(seg[i])) i++;
            prefix = seg.Substring(0, i);
            while (i < seg.Length)
            {
                int st = i;
                while (i < seg.Length && char.IsLetter(seg[i])) i++;
                string w = seg.Substring(st, i - st);
                words.Add(w);
                int ss = i;
                while (i < seg.Length && !char.IsLetter(seg[i])) i++;
                seps.Add(seg.Substring(ss, i - ss));
            }
            if (words.Count == 0 || words.Count > 6) return null;
            var sb = new StringBuilder(prefix);
            for (int k = 0; k < words.Count; k++)
            {
                string low = words[k].ToLowerInvariant();
                string tr;
                if (!_funcWords.TryGetValue(low, out tr)) return null;
                if (k == 0 && char.IsUpper(words[k][0]) && tr.Length > 0)
                    tr = char.ToUpperInvariant(tr[0]) + tr.Substring(1);
                sb.Append(tr).Append(seps[k]);
            }
            string res = sb.ToString();
            if (HasLatinRun(res, 1)) return null;
            return res;
        }

        /// <summary>Translates one text run between badges; null when it still holds English.</summary>
        static string SegmentTranslate(string seg)
        {
            if (string.IsNullOrEmpty(seg)) return seg;
            bool latin = false;
            for (int i = 0; i < seg.Length; i++) if (IsLatinLetter(seg[i])) { latin = true; break; }
            if (!latin) return seg;
            var map = _map;
            string hit;
            if (map.TryGetValue(seg, out hit)) return MirrorEdges(seg, hit);
            string t = seg.Trim();
            if (t.Length > 0 && t != seg && map.TryGetValue(t, out hit))
            {
                int lead = 0;
                while (lead < seg.Length && char.IsWhiteSpace(seg[lead])) lead++;
                int tail = 0;
                while (tail < seg.Length && char.IsWhiteSpace(seg[seg.Length - 1 - tail])) tail++;
                return seg.Substring(0, lead) + hit + seg.Substring(seg.Length - tail);
            }
            if (LooksLikeCode(seg)) return null;
            string sp = null;
            try { sp = SpliceTranslate(seg); } catch { }
            if (sp != null && sp.Length > 0 && sp != seg && !HasLatinRun(sp, 2)) return sp;
            string fb = null;
            try { fb = WordFallbackTranslate(seg); } catch { }
            if (fb != null && fb.Length > 0 && fb != seg && !HasLatinRun(fb, 2)) return fb;
            int cs = 0, ce = seg.Length - 1;
            while (cs < seg.Length && !char.IsLetter(seg[cs])) cs++;
            while (ce >= cs && !char.IsLetter(seg[ce])) ce--;
            string fn = null;
            try { fn = TranslateFunctionRun(seg); } catch { }
            if (fn != null && fn.Length > 0 && fn != seg) return fn;
            if (cs < seg.Length && (cs > 0 || ce < seg.Length - 1))
            {
                string core = seg.Substring(cs, ce - cs + 1);
                string ct = null;
                try { ct = SegmentTranslate(core); } catch { }
                if (ct != null && ct.Length > 0) return seg.Substring(0, cs) + ct + seg.Substring(ce + 1);
            }
            return null;
        }

        /// <summary>Builds "[E] Access cargo" style lines from separately translated runs.</summary>
        static string BadgeCompose(string text)
        {
            if (text.IndexOf('[') < 0 || text.IndexOf(']') < 0) return null;
            var sb = new StringBuilder(text.Length + 8);
            int i = 0;
            bool anyText = false, anyBadge = false;
            while (i < text.Length)
            {
                if (text[i] == '[')
                {
                    int close = -1;
                    for (int j = i + 1; j < text.Length && j - i <= 24; j++) { if (text[j] == ']') { close = j; break; } }
                    if (close > i + 1)
                    {
                        string inner = text.Substring(i + 1, close - i - 1).Trim();
                        string rep = null;
                        try { rep = BadgeInner(inner); } catch { }
                        if (rep != null && rep.Length > 0) { if (IsBareKeyChar(rep)) sb.Append(rep); else sb.Append('[').Append(rep).Append(']'); anyBadge = true; i = close + 1; continue; }
                    }
                    sb.Append('[');
                    i++;
                    continue;
                }
                int end = text.IndexOf('[', i);
                if (end < 0) end = text.Length;
                string seg = text.Substring(i, end - i);
                string tr = null;
                try { tr = SegmentTranslate(seg); } catch { }
                if (tr == null) return null;
                if (!string.Equals(seg, tr, StringComparison.Ordinal)) anyText = true;
                sb.Append(tr);
                i = end;
            }
            if (!anyText || !anyBadge) return null;
            string res = sb.ToString();
            if (string.Equals(res, text, StringComparison.Ordinal)) return null;
            if (HasLatinRun(res, 2)) return null;
            return res;
        }

        /// <summary>Translate a sentence built from a template plus keybind labels: "[E] Access cargo", "Press [E] to Dock".</summary>
        static string TemplateTranslate(string text)
        {
            var idx = _tpl;
            if (idx == null || idx.Count == 0) return null;
            var spans = new List<int[]>();
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] != '[')
                {
                    int bl = BareKeyLength(text, i);
                    if (bl > 0) { spans.Add(new int[] { i, i + bl }); i += bl; }
                    else i++;
                    continue;
                }
                int close = -1;
                for (int j = i + 1; j < text.Length && j - i <= 12; j++) { if (text[j] == ']') { close = j; break; } }
                if (close < 0) { i++; continue; }
                int runEnd = close + 1;
                while (runEnd < text.Length && text[runEnd] == '[')
                {
                    int c2 = -1;
                    for (int k2 = runEnd + 1; k2 < text.Length && k2 - runEnd <= 12; k2++) { if (text[k2] == ']') { c2 = k2; break; } }
                    if (c2 < 0) break;
                    runEnd = c2 + 1;
                }
                spans.Add(new int[] { i, runEnd });
                i = runEnd;
            }
            if (spans.Count == 0) return null;
            var masked = new StringBuilder(text.Length + 8);
            int cur = 0;
            for (int s2 = 0; s2 < spans.Count; s2++)
            {
                masked.Append(text, cur, spans[s2][0] - cur);
                masked.Append(KeyMarker);
                cur = spans[s2][1];
            }
            masked.Append(text, cur, text.Length - cur);
            string key = Squeeze(masked.ToString());
            KeyValuePair<string, string> hit;
            if (!idx.TryGetValue(key, out hit)) return null;
            string tr = hit.Value;
            var sb = new StringBuilder();
            int g = 0;
            int p2 = 0;
            while (p2 < tr.Length)
            {
                int m = tr.IndexOf(KeyMarker, p2, StringComparison.Ordinal);
                if (m < 0) { sb.Append(tr, p2, tr.Length - p2); break; }
                sb.Append(tr, p2, m - p2);
                string grp = text.Substring(spans[Math.Min(g, spans.Count - 1)][0], spans[Math.Min(g, spans.Count - 1)][1] - spans[Math.Min(g, spans.Count - 1)][0]);
                sb.Append(grp);
                if (g < spans.Count - 1) g++;
                p2 = m + KeyMarker.Length;
            }
            return sb.ToString();
        }

        /// <summary>Translate the tail of a keybind-prefixed label: "[E] Access cargo", "[W][A][S][D] to move", "[1] - to move".</summary>
        static string KeyPrefixTranslate(string text)
        {
            var map = _map;
            if (map == null || map.Count == 0) return null;
            int len = text.Length;
            int i = 0;
            while (i < len && char.IsWhiteSpace(text[i])) i++;
            var keys = new StringBuilder();
            keys.Append(text.Substring(0, i));
            int groups = 0;
            while (i < len && text[i] == '[')
            {
                int close = text.IndexOf(']', i + 1);
                if (close < 0 || close - i > 8) break;
                keys.Append(text, i, close - i + 1);
                i = close + 1;
                groups++;
                while (i < len && (text[i] == ' ' || text[i] == '\t' || text[i] == '-' || text[i] == '\u2013')) { keys.Append(text[i]); i++; }
            }
            if (groups == 0) return null;
            string rest = text.Substring(i);
            if (rest.Length < 2) return null;
            string tail = TranslateExactOrTrimmed(rest, map);
            if (tail == null) { try { tail = PrefixTranslate(rest); } catch { } }
            if (tail == null || tail.Length == 0) return null;
            return keys.ToString() + tail;
        }

        static string TranslateExactOrTrimmed(string s, Dictionary<string, string> map)
        {
            string hit;
            if (map.TryGetValue(s, out hit)) return hit;
            string tr = s.Trim();
            if (tr.Length > 0 && tr.Length != s.Length && map.TryGetValue(tr, out hit))
            {
                int lead = 0;
                while (lead < s.Length && char.IsWhiteSpace(s[lead])) lead++;
                int tailn = 0;
                while (tailn < s.Length && char.IsWhiteSpace(s[s.Length - 1 - tailn])) tailn++;
                return s.Substring(0, lead) + hit + s.Substring(s.Length - tailn);
            }
            return null;
        }

        /// <summary>Short key labels like [E], E, WASD, 1 may stay untranslated inside a translated line.</summary>
        static bool IsKeepToken(string w)
        {
            if (w.Length <= 2) return true;
            for (int i = 0; i < w.Length; i++)
            {
                char c = w[i];
                if (char.IsLetter(c) && !char.IsUpper(c)) return false;
            }
            return true;
        }

        /// <summary>A Latin run of 4+ letters outside brackets means the line is still partly English.</summary>
        static bool HasLongLatin(string s)
        {
            int run = 0;
            int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '[' || c == '(' || c == '{') depth++;
                else if (c == ']' || c == ')' || c == '}') { if (depth > 0) depth--; }
                if (depth > 0) { run = 0; continue; }
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) { run++; if (run >= 4) return true; }
                else run = 0;
            }
            return false;
        }

        static bool HasLatinWord(string t)
        {
            int run = 0;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) { run++; if (run >= 3) return true; }
                else run = 0;
            }
            return false;
        }

        static void Ensure()
        {
            if (_ready) return;
            lock (_lock)
            {
                if (_ready) return;
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    string path = DictPath;
                    if (File.Exists(path))
                    {
                        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                        {
                            var t = line.Trim();
                            if (t.Length == 0 || t.StartsWith("#") || t.StartsWith("//")) continue;
                            int eq = -1;
                            for (int i = 0; i < line.Length; i++)
                            {
                                if (line[i] != '=') continue;
                                if (i > 0 && line[i - 1] == '\\') continue;
                                eq = i;
                                break;
                            }
                            if (eq <= 1) continue;
                            string k = Unescape(line.Substring(0, eq));
                            string v = Unescape(line.Substring(eq + 1));
                            if (k.Length > 0) map[k] = v;
                        }
                    }
                }
                catch { }
                _map = map;
                try { BuildWordIndex(map); BuildPrefixIndex(map); BuildFragmentIndex(map); BuildTemplateIndex(map); BuildShrinkIndex(map); BuildSrcIndex(map); LoadRuntimeCompact(); if (DebugHits) Beat("indexes ready, entries=" + map.Count); if (map.Count == 0) { try { File.AppendAllText(Path.Combine(LogDir(), "hook_crash.txt"), "WARNING: dictionary is empty - Data/localization_ru.txt missing or unreadable" + Environment.NewLine, new UTF8Encoding(false)); } catch { } } } catch { }
                _ready = true;
            }
        }

        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            return s.Replace("\\=", "\u0001").Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t").Replace("\\\\", "\\").Replace("\u0001", "=");
        }

        /// <summary>Translate one string. Never throws.</summary>
        static Dictionary<string, string> _rt;

        /// <summary>Live-editable shortening table: a full translation on the left, a shorter phrasing on the right.</summary>
        static void LoadRuntimeCompact()
        {
            try
            {
                string dir = Path.Combine(BaseDir(), "Data");
                string file = Path.Combine(dir, "compact_runtime.txt");
                if (!File.Exists(file)) { _rt = null; return; }
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    int eq = line.IndexOf('=');
                    if (eq < 1) continue;
                    string from = line.Substring(0, eq).Trim();
                    string to = line.Substring(eq + 1).Trim();
                    if (from.Length > 0 && to.Length > 0 && to.Length < from.Length) map[from] = to;
                }
                _rt = map;
            }
            catch { _rt = null; }
        }

        [ThreadStatic] static int _depth;

        public static string T(string text)
        {
#if TEST_RIG
            try { RuTest.Tick(); } catch { }
#endif
            if (text == null) return null;
            bool top = _depth == 0;
            if (top) _lastSourceEn = null;
            Dump(text);
            if (_depth > 32) { if (_depth == 33) { try { Beat("recursion guard reached"); } catch { } } return text; }
            if (text != null && text.Length > 2 && text.IndexOf('/') >= 0 && IsAssetPath(text)) return text;
            if (text != null && text.Length > 4000) return text;
            _depth++;
            try
            {
                string result = TWrap(text);
                if (top && !string.Equals(result, text, StringComparison.Ordinal)) _lastSourceEn = text;
#if TEST_RIG
                try { RuTest.NoteTranslation(text, result); } catch { }
#endif
                return result;
            }
            catch (Exception ex)
            {
                try { Beat("T exception " + ex.GetType().Name + ": " + ex.Message); } catch { }
                return text;
            }
            finally { _depth--; }
        }


        static readonly Dictionary<Type, HashSet<char>> _glyphs = new Dictionary<Type, HashSet<char>>();
        static readonly Dictionary<string, string> _fixCache = new Dictionary<string, string>();
        static readonly object _fixLock = new object();
        static int _missLog;

        static HashSet<char> GlyphSet(object font)
        {
            if (font == null) return null;
            Type t = font.GetType();
            HashSet<char> set;
            if (_glyphs.TryGetValue(t, out set)) return set;
            set = null;
            try
            {
                object src = null;
                foreach (var name in new[] { "CharacterMap", "Characters", "Glyphs", "_characterMap", "_glyphs", "characterMap", "glyphs" })
                {
                    var pi = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (pi != null) { try { src = pi.GetValue(font, null); } catch { } }
                    if (src == null)
                    {
                        var fi = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (fi != null) { try { src = fi.GetValue(font); } catch { } }
                    }
                    if (src != null) break;
                }
                if (src is System.Collections.IDictionary d)
                {
                    set = new HashSet<char>();
                    foreach (var k in d.Keys) if (k is char) set.Add((char)k);
                }
                else if (src is System.Collections.IEnumerable e && !(src is string))
                {
                    set = new HashSet<char>();
                    foreach (var o in e)
                    {
                        if (o is char) { set.Add((char)o); continue; }
                        if (o == null) continue;
                        var cp = o.GetType().GetProperty("Character");
                        if (cp != null) { try { object v = cp.GetValue(o, null); if (v is char) set.Add((char)v); } catch { } }
                    }
                }
            }
            catch { set = null; }
            if (set != null && set.Count == 0) set = null;
            _glyphs[t] = set;
            return set;
        }

        /// <summary>Drops or substitutes characters the given font has no glyph for. SpriteFont.MeasureString throws on those.</summary>
        public static string Fix(object font, string text)
        {
            if (string.IsNullOrEmpty(text) || font == null) return text;
            // A standalone key badge is measured to centre it (and to compose coloured hint lines).
            // MeasureString is not translated, so map the badge here as well: otherwise layout uses
            // the long English token ([LeftShift], [PageDown], ...) while DrawString renders the
            // shorter Russian label and shifts it left, out of its own frame. Sentences and already
            // translated badges are left untouched by BadgeTranslate.
            try
            {
                if (text.Length >= 3 && text[0] == '[' && text[text.Length - 1] == ']')
                {
                    string badge = BadgeTranslate(text);
                    if (!string.IsNullOrEmpty(badge)) text = badge;
                }
            }
            catch { }
            HashSet<char> set = GlyphSet(font);
            if (set == null) return text;
            string cached;
            lock (_fixLock) { if (_fixCache.TryGetValue(text, out cached)) return cached; }
            bool bad = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == ' ' || c == '\n' || c == '\r' || c == '\t') continue;
                if (!set.Contains(c)) { bad = true; break; }
            }
            string res = text;
            if (bad)
            {
                var sb = new StringBuilder(text.Length);
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c == ' ' || c == '\n' || c == '\r' || c == '\t' || set.Contains(c)) { sb.Append(c); continue; }
                    string rep;
                    if (_safeMap.TryGetValue(c, out rep))
                    {
                        for (int j = 0; j < rep.Length; j++) if (set.Contains(rep[j])) sb.Append(rep[j]);
                    }
                    else
                    {
                        if (_missLog++ < 200) { try { Beat("no glyph U+" + ((int)c).ToString("X4") + " font=" + font.GetType().Name + " in: " + text); } catch { } }
                    }
                }
                res = sb.ToString();
            }
            lock (_fixLock) { if (_fixCache.Count < 20000) _fixCache[text] = res; }
            return res;
        }

        static readonly Dictionary<char, string> _safeMap = new Dictionary<char, string>
        {
            { '\u00D7', "x" }, { '\u2014', "-" }, { '\u2013', "-" }, { '\u2212', "-" },
            { '\u2026', "..." }, { '\u00AB', "\"" }, { '\u00BB', "\"" },
            { '\u201C', "\"" }, { '\u201D', "\"" }, { '\u2018', "'" }, { '\u2019', "'" },
            { '\u2116', "N" }, { '\u00B0', "o" }, { '\u2122', "" }, { '\u00A9', "(c)" },
            { '\u00AE', "(r)" }, { '\u00B7', "." }, { '\u2022', "-" }, { '\u20AC', "EUR" },
            { '\u00A0', " " }, { '\u2009', " " }, { '\u2011', "-" }, { '\u2192', "->" },
            { '\u2264', "<=" }, { '\u2265', ">=" }, { '\u00B1', "+-" },
        };
        static int _sanitized;

        static bool SafeChar(char c, string src)
        {
            if (c >= 0x20 && c <= 0x7E) return true;          // printable ASCII
            if (c >= 0x400 && c <= 0x4FF) return true;        // Cyrillic
            if (c == '\n' || c == '\r' || c == '\t') return true;
            if (!string.IsNullOrEmpty(src) && src.IndexOf(c) >= 0) return true;   // the English text used it, so the font has it
            return false;
        }

        /// <summary>Replaces characters the game font may not contain: a missing glyph makes SpriteFont.MeasureString throw.</summary>
        static string Sanitize(string ru, string src)
        {
            if (string.IsNullOrEmpty(ru)) return ru;
            int bad = -1;
            for (int i = 0; i < ru.Length; i++)
            {
                if (!SafeChar(ru[i], src)) { bad = i; break; }
            }
            if (bad < 0) return ru;
            var sb = new StringBuilder(ru.Length + 8);
            for (int i = 0; i < ru.Length; i++)
            {
                char c = ru[i];
                if (SafeChar(c, src)) { sb.Append(c); continue; }
                string rep;
                if (_safeMap.TryGetValue(c, out rep)) sb.Append(rep);
                else sb.Append('?');
                if (_sanitized < 200)
                {
                    _sanitized++;
                    try { Beat("sanitized char U+" + ((int)c).ToString("X4") + " in: " + ru); } catch { }
                }
            }
            return sb.ToString();
        }

        // ---- post-processing: numerals, leftover English fragments, glued units, spacing ----
        static readonly string[] _bareWords = { "Space", "Enter", "Esc", "Escape", "Tab", "Shift", "Ctrl", "Alt", "Home", "End", "Up", "Down", "Left", "Right", "Insert", "Delete", "Backspace", "CapsLock", "PgUp", "PgDn", "PrtSc" };

        /// <summary>Length of a bare key name at i ("F5", the "F5" inside "F5key", "MB 4"), or 0.</summary>
        static readonly string[] _keyHints = { "[", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "MB", "Space", "Enter", "Ctrl", "Shift", "Alt", "Tab", "Esc", "Numpad", "Num0" };

        /// <summary>Cheap pre-check so template matching only runs on text that can hold a key slot.</summary>
        static bool HasKeySlot(string s)
        {
            for (int i = 0; i < _keyHints.Length; i++)
                if (s.IndexOf(_keyHints[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static int BareKeyLength(string s, int i)
        {
            if (i > 0 && char.IsLetterOrDigit(s[i - 1])) return 0;
            char c = s[i];
            if ((c == 'F' || c == 'f') && i + 1 < s.Length && char.IsDigit(s[i + 1]))
            {
                int j = i + 1, n = 0;
                while (j < s.Length && char.IsDigit(s[j]) && n < 2) { j++; n++; }
                int num;
                if (int.TryParse(s.Substring(i + 1, j - i - 1), out num) && num >= 1 && num <= 12) return j - i;
                return 0;
            }
            if ((c == 'M' || c == 'm') && i + 2 < s.Length && (s[i + 1] == 'B' || s[i + 1] == 'b') && s[i + 2] >= '1' && s[i + 2] <= '6') return 3;
            for (int k = 0; k < _bareWords.Length; k++)
            {
                string w = _bareWords[k];
                if (string.CompareOrdinal(s, i, w, 0, w.Length) != 0) continue;
                int e = i + w.Length;
                if (e < s.Length && (char.IsLetterOrDigit(s[e]) || s[e] == '_')) continue;
                return w.Length;
            }
            return 0;
        }

        /// <summary>True when the text still holds an untranslated run of English words.</summary>
        static bool HasLatinRun(string s, int minWords)
        {
            int run = 0, i = 0;
            while (i < s.Length)
            {
                if (IsLatinLetter(s[i]))
                {
                    int j = i;
                    while (j < s.Length && (IsLatinLetter(s[j]) || s[j] == '\'' || s[j] == '-')) j++;
                    if (j - i >= 2) { run++; if (run >= minWords) return true; }
                    i = j;
                }
                else { if (!char.IsWhiteSpace(s[i])) run = 0; i++; }
            }
            return false;
        }

        static bool IsLatinLetter(char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); }
        static bool IsCyrLetter(char c) { return c >= '\u0400' && c <= '\u04FF'; }

        /// <summary>True when the slice is not glued into a longer word on either side.</summary>
        static bool WordBounded(string s, int start, int len)
        {
            if (start > 0)
            {
                char p = s[start - 1], f = s[start];
                if ((char.IsLetterOrDigit(p) || p == '_') && (char.IsLetterOrDigit(f) || f == '_')) return false;
            }
            int end = start + len;
            if (end < s.Length)
            {
                char l = s[end - 1], n = s[end];
                if ((char.IsLetterOrDigit(l) || l == '_') && (char.IsLetterOrDigit(n) || n == '_')) return false;
            }
            return true;
        }

        /// <summary>Rejects a splice that leaves Latin letters glued to Cyrillic inside one word.</summary>
        static bool HasMixedWord(string s)
        {
            for (int i = 1; i < s.Length; i++)
            {
                char a = s[i - 1], b = s[i];
                if (IsLatinLetter(a) && IsCyrLetter(b)) return true;
                if (IsCyrLetter(a) && IsLatinLetter(b)) return true;
            }
            return false;
        }

        static readonly string[][] _numForms = new string[][]
        {
            new[] { "кредит", "кредита", "кредитов" }, new[] { "очко", "очка", "очков" },
            new[] { "сектор", "сектора", "секторов" }, new[] { "попытка", "попытки", "попыток" },
            new[] { "штука", "штуки", "штук" }, new[] { "дрон", "дрона", "дронов" },
            new[] { "модуль", "модуля", "модулей" }, new[] { "корабль", "корабля", "кораблей" },
            new[] { "тонна", "тонны", "тонн" }, new[] { "единица", "единицы", "единиц" },
            new[] { "уровень", "уровня", "уровней" }, new[] { "час", "часа", "часов" },
            new[] { "минута", "минуты", "минут" }, new[] { "секунда", "секунды", "секунд" },
            new[] { "метр", "метра", "метров" }, new[] { "процент", "процента", "процентов" },
            new[] { "ящик", "ящика", "ящиков" }, new[] { "контейнер", "контейнера", "контейнеров" },
            new[] { "патрон", "патрона", "патронов" }, new[] { "ракета", "ракеты", "ракет" },
            new[] { "бомба", "бомбы", "бомб" }, new[] { "слот", "слота", "слотов" },
            new[] { "место", "места", "мест" }, new[] { "задание", "задания", "заданий" },
            new[] { "награда", "награды", "наград" }, new[] { "день", "дня", "дней" },
            new[] { "экипаж", "экипажа", "экипажей" }, new[] { "деталь", "детали", "деталей" },
            new[] { "груз", "груза", "грузов" }, new[] { "звезда", "звезды", "звёзд" },
            new[] { "мина", "мины", "мин" }, new[] { "турель", "турели", "турелей" },
            new[] { "пушка", "пушки", "пушек" }, new[] { "ствол", "ствола", "стволов" },
            new[] { "отсек", "отсека", "отсеков" }, new[] { "кристалл", "кристалла", "кристаллов" },
        };
        static readonly Dictionary<string, int> _numIndex = BuildNumIndex();
        static Dictionary<string, int> BuildNumIndex()
        {
            var d = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int f = 0; f < _numForms.Length; f++)
                for (int j = 0; j < 3; j++) if (!d.ContainsKey(_numForms[f][j])) d[_numForms[f][j]] = f * 4 + j;
            return d;
        }
        static int NounForm(long n)
        {
            long m100 = n % 100;
            if (m100 >= 11 && m100 <= 14) return 2;
            long m10 = n % 10;
            if (m10 == 1) return 0;
            if (m10 >= 2 && m10 <= 4) return 1;
            return 2;
        }

        /// <summary>"4 кредитов" -> "4 кредита": Russian numeral agreement for counted nouns.</summary>
        static string FixNumerals(string s)
        {
            if (s.Length < 4 || _numIndex.Count == 0) return s;
            var sb = new StringBuilder(s.Length + 4);
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c < '0' || c > '9') { sb.Append(c); i++; continue; }
                int numStart = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                string digits = s.Substring(numStart, i - numStart);
                sb.Append(digits);
                int j = i;
                while (j < s.Length && s[j] == ' ') j++;
                if (j == i || j >= s.Length || !IsCyrLetter(s[j])) continue;
                int w = j;
                while (w < s.Length && IsCyrLetter(s[w])) w++;
                string word = s.Substring(j, w - j);
                int packed;
                if (!_numIndex.TryGetValue(word, out packed)) continue;
                long n;
                if (!long.TryParse(digits, out n)) continue;
                string want = _numForms[packed / 4][NounForm(n)];
                if (want == word) continue;
                sb.Append(s, i, j - i);
                sb.Append(want);
                i = w;
            }
            return sb.ToString();
        }

        /// <summary>Drops an English " key" left over after a translated "клавиша X" phrase.</summary>
        static string FixKeyLeftovers(string s)
        {
            if (s.IndexOf("key", StringComparison.Ordinal) < 0) return s;
            if (s.IndexOf("клавиш", StringComparison.Ordinal) < 0 && s.IndexOf("кнопк", StringComparison.Ordinal) < 0) return s;
            int idx = s.IndexOf(" key", StringComparison.Ordinal);
            if (idx < 0) return s;
            var sb = new StringBuilder(s.Length);
            int pos = 0;
            while (idx >= 0)
            {
                sb.Append(s, pos, idx - pos);
                int after = idx + 4;
                if (after < s.Length && (s[after] == '.' || s[after] == ',')) { sb.Append(s[after]); after++; }
                pos = after;
                idx = s.IndexOf(" key", pos, StringComparison.Ordinal);
            }
            sb.Append(s, pos, s.Length - pos);
            return sb.ToString();
        }

        /// <summary>Inserts a missing space where a digit or a closing bracket is glued to Cyrillic ("[F5]в").</summary>
        static string FixGluedUnits(string s)
        {
            if (s.Length < 2) return s;
            StringBuilder sb = null;
            for (int i = 1; i < s.Length; i++)
            {
                char a = s[i - 1], b = s[i];
                bool glue = IsCyrLetter(b) && (a >= '0' && a <= '9') && (i - 1 == 0 || char.IsWhiteSpace(s[i - 2]) || "([,.;:!?\"'\u00AB".IndexOf(s[i - 2]) >= 0);
                if (!glue) { if (sb != null) sb.Append(b); continue; }
                if (sb == null) { sb = new StringBuilder(s.Length + 8); sb.Append(s, 0, i); }
                sb.Append(' ').Append(b);
            }
            return sb == null ? s : sb.ToString();
        }

        static string PostFix(string r)
        {
            if (string.IsNullOrEmpty(r)) return r;
            if (!HasCyrillic(r)) return r;
            r = FixNumerals(r);
            r = FixKeyLeftovers(r);
            r = FixGluedUnits(r);
            r = FixSentenceSpace(r);
            r = TidySpaces(r);
            return r;
        }

        /// <summary>Only a terminal dot glues to the previous word; " .flt" and " ..." must stay intact.</summary>
        static string FixSentenceSpace(string s)
        {
            if (s.IndexOf(" .", StringComparison.Ordinal) < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == ' ' && i + 1 < s.Length && s[i + 1] == '.')
                {
                    bool doubleDot = i + 2 < s.Length && s[i + 2] == '.';
                    bool endsSentence = i + 2 >= s.Length || s[i + 2] == ' ' || s[i + 2] == '\n' || s[i + 2] == '\r';
                    if (!doubleDot && endsSentence) continue;
                }
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        static string TWrap(string text)
        {
            string r;
            bool composed;
            try { r = TCore(text); composed = _composed; } catch { r = text; composed = false; }
            if (r == null) r = text;
            if (Disable) return text;
            try { r = ReplaceBadges(r); } catch { }
            var rt = _rt;
            if (rt != null && rt.Count > 0)
            {
                string shortened;
                if (rt.TryGetValue(r, out shortened)) r = shortened;
            }
            if (!ReferenceEquals(r, text)) { try { r = Sanitize(r, text); } catch { } }
            try { if (composed) r = PostFix(r); } catch { }
            return r;
        }

        /// <summary>SQL statements and asset ids must survive verbatim: translating them corrupts logs and lookups.</summary>
        static bool LooksLikePath(string s)
        {
            if (s.IndexOf(":\\", StringComparison.Ordinal) >= 0) return true;
            if (s.IndexOf("\\", StringComparison.Ordinal) >= 0 && (s.IndexOf(".flt") >= 0 || s.IndexOf(".xnb") >= 0 || s.IndexOf(".pfb") >= 0)) return true;
            return false;
        }

        /// <summary>Похоже на путь к файлу/ассету: "Content/Wave Bank.xwb", "Data\\x.json". Такие строки не трогаем никогда.</summary>
        static bool IsAssetPath(string s)
        {
            if (s.Length == 0 || s.Length > 80) return false;
            if (s.IndexOf('/') < 0 && s.IndexOf('\\') < 0) return false;
            int dot = s.LastIndexOf('.');
            if (dot < 0 || s.Length - dot < 2 || s.Length - dot > 6) return false;
            for (int i = dot + 1; i < s.Length; i++) if (!char.IsLetterOrDigit(s[i])) return false;
            int spaces = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == ' ') { spaces++; if (spaces > 3) return false; continue; }
                if (c == '\u0400' || (c >= '\u0401' && c <= '\u0451')) return false; // кириллица — это уже текст
            }
            return true;
        }

        /// <summary>All-uppercase latin label ("QUIT", "SELECT", "SAVE AND EXIT") — the game shouts button names.</summary>
        static bool LooksAllCaps(string s)
        {
            if (s.Length < 2 || s.Length > 60) return false;
            bool hasUpper = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= 'a' && c <= 'z') return false;
                if (c >= 'A' && c <= 'Z') hasUpper = true;
            }
            return hasUpper;
        }

        static bool LooksLikeCode(string s)
        {
            int i = 0, n = s.Length;
            while (i < n && char.IsWhiteSpace(s[i])) i++;
            if (i >= n) return false;
            if (s.IndexOf(' ') < 0)
            {
                if (s.IndexOf('_') >= 0) return true;
                return false;
            }
            int w = i;
            while (w < n && char.IsLetter(s[w])) w++;
            int len = w - i;
            if (len < 3 || len > 7) return false;
            char c0 = s[i];
            if (c0 != 's' && c0 != 'i' && c0 != 'u' && c0 != 'd' && c0 != 'c' && c0 != 'a') return false;
            string head = s.Substring(i, len).ToLowerInvariant();
            bool sql = head == "select" || head == "insert" || head == "update" || head == "delete" || head == "create" || head == "alter";
            if (!sql) return false;
            return s.IndexOf(" from ", StringComparison.Ordinal) >= 0 || s.IndexOf(" where ", StringComparison.Ordinal) >= 0
                || s.IndexOf(" into ", StringComparison.Ordinal) >= 0 || s.IndexOf(" set ", StringComparison.Ordinal) >= 0;
        }

        // ---- склейки: шёпот, чертежи модулей, Kill/Corpse с именами ----
        // Имена, у которых значение словаря отсутствует, латинское или является обычным словом
        // (Budd=Budd, Hope=Надеж., Dot=Точка и т.п.), а также пара имён вне словаря.
        static readonly Dictionary<string, string> _nameRu = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // квестовые/агентские имена
            { "Budd", "Бадд" }, { "Gary", "Гэри" }, { "Hope", "Хоуп" }, { "Kali", "Кали" },
            { "Mick", "Мик" }, { "Xorb", "Ксорб" }, { "Zero", "Зеро" }, { "Zoey", "Зои" },
            // имена из AGENTBAG.defaultBadguyNames / genericCrewNames, которые словарь перевёл как слова
            { "Ace", "Эйс" }, { "Add", "Эдд" }, { "Alease", "Элиз" }, { "Alger", "Элджер" },
            { "Almond", "Алмонд" }, { "Almon", "Алмон" }, { "Ambers", "Эмберс" }, { "Art", "Арт" },
            { "Autumn", "Отэм" }, { "Bee", "Би" }, { "Blanch", "Бланш" }, { "Bliss", "Блисс" },
            { "Buddy", "Бадди" }, { "Cap", "Кэп" }, { "Cleave", "Клив" }, { "Colon", "Колон" },
            { "Corean", "Корин" }, { "Dot", "Дот" }, { "Early", "Эрли" }, { "Ebb", "Эбб" },
            { "Elease", "Элиз" }, { "Ermine", "Эрмин" }, { "Fae", "Фэй" }, { "Fed", "Фед" },
            { "Fleet", "Флит" }, { "French", "Френч" }, { "Gauge", "Гейдж" }, { "Gaz", "Гэз" },
            { "Gee", "Джи" }, { "Genie", "Джини" }, { "German", "Герман" }, { "Ginger", "Джинджер" },
            { "Golden", "Голден" }, { "Graves", "Грейвс" }, { "Green", "Грин" }, { "Ham", "Хэм" },
            { "Handy", "Хэнди" }, { "Hat", "Хэт" }, { "Icy", "Айси" }, { "Irl", "Ирл" },
            { "Ivory", "Айвори" }, { "Jewel", "Джуэл" }, { "Job", "Джоб" }, { "Joy", "Джой" },
            { "Kem", "Кем" }, { "Kit", "Кит" }, { "Kyrie", "Кири" }, { "Leaner", "Линер" },
            { "Lemon", "Лемон" }, { "Les", "Лэс" }, { "Little", "Литтл" }, { "Loyal", "Лойал" },
            { "Lyric", "Лирик" }, { "Manly", "Мэнли" }, { "May", "Мэй" }, { "Miner", "Майнер" },
            { "Minor", "Майнор" }, { "Noble", "Ноубл" }, { "Olive", "Олив" }, { "Orange", "Орандж" },
            { "Othel", "Отил" }, { "Paris", "Парис" }, { "Pearly", "Пёрли" }, { "Raven", "Рэйвен" },
            { "Red", "Рэд" }, { "River", "Ривер" }, { "Royal", "Ройал" }, { "Saint", "Сейнт" },
            { "Shade", "Шейд" }, { "Sky", "Скай" }, { "Son", "Сон" }, { "Stormy", "Сторми" },
            { "Stone", "Стоун" }, { "Tab", "Тэб" }, { "Talon", "Талон" }, { "Tea", "Ти" },
            { "Toy", "Той" }, { "Trace", "Трейс" }, { "Unique", "Юник" }, { "Urban", "Урбан" },
            { "Vernal", "Вернал" }, { "Violet", "Вайолет" }, { "Von", "Вон" }, { "Yee", "Йи" },
            { "Young", "Янг" },
            // имена, которых нет в словаре в кириллице
            { "Lucile", "Люсиль" }, { "Lurana", "Лурана" }, { "Luster", "Ластер" },
        };

        // Формы, которые не склоняются: женские имена на согласную/ь/й, а также имена на -и/-у/-о/-е.
        static readonly HashSet<string> _nameIndecl = new HashSet<string>(StringComparer.Ordinal)
        {
            // defaultGirlNames + агенты
            "Энн", "Бев", "Деб", "Джейн", "Дот", "Лив", "Лиз", "Лин", "Луз", "Мэг", "Нэн", "Пэм", "Хоуп",
            "Фэй", "Кей", "Мэй", "Джой", "Гей", "Любовь",
            // женские имена из badguy/crew на согласную и ь
            "Агнес", "Агнесс", "Бетти", "Вивиан", "Глэдис", "Грейс", "Джаклин", "Джанет", "Джойс", "Джудит",
            "Дорис", "Ивонн", "Ирен", "Карен", "Клэр", "Кэрол", "Лилиан", "Линда", "Лорен", "Мари", "Мод",
            "Мэгги", "Мэйбл", "Мэрион", "Нэнси", "Перл", "Пэтси", "Рэйчел", "Сара", "Стейси", "Сьюзан",
            "Трейси", "Тэмми", "Хейзел", "Хелен", "Шерил", "Шэрон", "Эвелин", "Эдит", "Элейн", "Эллен",
            "Элисон", "Эстер", "Эстель", "Этель",
            // женские имена из crew на ь (и прочие)
            "Адель", "Анабель", "Бланш", "Блисс", "Вайолет", "Гризель", "Джинджер", "Джоэль", "Джуэл", "Жизель",
            "Изобель", "Изабель", "Люсиль", "Мариэль", "Мишель", "Мозель", "Николь", "Ноэль", "Олив", "Отэм",
            "Ракель", "Рэйвен", "Сесиль", "Шанель", "Эйтель", "Элиз", "Эмберс", "Эрмин",
            // имена с гласной перед -а/-я (не склоняются)
            "Ая", "Беа", "Джиа", "Зоа", "Киа", "Кья", "Леа", "Миа", "Ниа", "Ноа", "Ня", "Тиа",
        };

        static bool IsLatNameLetter(char c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); }
        static bool IsRuNameLetter(char c) { return (c >= 'А' && c <= 'Я') || (c >= 'а' && c <= 'я') || c == 'Ё' || c == 'ё'; }

        /// <summary>Шёпот: "To &lt;имя&gt;: &lt;текст&gt;" → "Кому &lt;имя&gt;: &lt;текст&gt;". Имя и текст не переводятся.
        /// Правило только для шаблона "^To &lt;имя&gt;: " (имя 1..24 символа, без ':') — обычные "To ..." не затрагиваются.</summary>
        static string WhisperTranslate(string text)
        {
            if (text == null || text.Length < 6) return null;
            if (text[0] != 'T' || text[1] != 'o' || text[2] != ' ') return null;
            int colon = text.IndexOf(':', 3);
            if (colon < 4 || colon + 1 >= text.Length) return null;
            bool spaced = text[colon + 1] == ' ';
            int len = colon - 3;
            if (len < 1 || len > 24) return null;
            for (int i = 3; i < colon; i++)
            {
                char c = text[i];
                if (c == ':' || c == '\n' || c == '\r' || c == '\t') return null;
            }
            if (text[3] == ' ' || text[colon - 1] == ' ') return null;
            return "Кому " + text.Substring(3, len) + (spaced ? text.Substring(colon) : ": " + text.Substring(colon + 1));
        }

        /// <summary>Только имя-токен с заглавной буквы (латиница/кириллица), 2..24 символа; без пробелов и знаков.</summary>
        static bool IsNameToken(string s)
        {
            if (s == null || s.Length < 2 || s.Length > 24) return false;
            char c0 = s[0];
            if (!((c0 >= 'A' && c0 <= 'Z') || c0 == 'Ё' || (c0 >= 'А' && c0 <= 'Я'))) return false;
            for (int i = 1; i < s.Length; i++)
            {
                char c = s[i];
                if (IsLatNameLetter(c) || IsRuNameLetter(c) || c == '-' || c == '\'') continue;
                return false;
            }
            return true;
        }

        /// <summary>Значение словаря похоже на русское имя: одно слово с заглавной кириллической буквы, 2..24 символа.</summary>
        static bool IsRuNameValue(string v)
        {
            if (v == null || v.Length < 2 || v.Length > 24) return false;
            if (!(v[0] == 'Ё' || (v[0] >= 'А' && v[0] <= 'Я'))) return false;
            for (int i = 1; i < v.Length; i++)
            {
                char c = v[i];
                if (c == 'Ё' || c == 'ё' || (c >= 'а' && c <= 'я')) continue;
                if (c == '-' && i + 1 < v.Length && v[i + 1] != '-') continue;
                return false;
            }
            return true;
        }

        static bool IsRuNameInput(string s)
        {
            if (s == null || s.Length < 2 || s.Length > 24) return false;
            char c0 = s[0];
            if (!(c0 == 'Ё' || (c0 >= 'А' && c0 <= 'Я'))) return false;
            for (int i = 1; i < s.Length; i++)
            {
                char c = s[i];
                if (IsRuNameLetter(c) || c == '-' || c == '\'') continue;
                return false;
            }
            return true;
        }

        static string DeclineNameSimple(string s, bool genitive)
        {
            if (s == null || s.Length < 2) return s;
            if (_nameIndecl.Contains(s)) return s;
            char last = s[s.Length - 1];
            if (last == 'а')
            {
                string stem = s.Substring(0, s.Length - 1);
                if (genitive)
                {
                    char c = stem[stem.Length - 1];
                    if (c == 'г' || c == 'к' || c == 'х' || c == 'ж' || c == 'ш' || c == 'щ' || c == 'ч' || c == 'ц') return stem + "и";
                    return stem + "ы";
                }
                return stem + "у";
            }
            if (last == 'я') return s.Substring(0, s.Length - 1) + (genitive ? "и" : "ю");
            if (last == 'й' || last == 'ь') return s.Substring(0, s.Length - 1) + "я";
            if (last == 'о' || last == 'е' || last == 'ё' || last == 'и' || last == 'у' || last == 'ю' || last == 'э' || last == 'ы') return s;
            return s + "а";
        }

        /// <summary>Склонение русского имени: винительный (Kill) или родительный (Corpse of); дефисные части склоняются отдельно.</summary>
        static string DeclineName(string ru, bool genitive)
        {
            if (string.IsNullOrEmpty(ru)) return ru;
            if (ru.IndexOf('-') > 0 && ru.IndexOf('-') < ru.Length - 1)
            {
                string[] parts = ru.Split('-');
                for (int i = 0; i < parts.Length; i++) parts[i] = DeclineNameSimple(parts[i], genitive);
                return string.Join("-", parts);
            }
            return DeclineNameSimple(ru, genitive);
        }

        /// <summary>Русская форма имени: из таблицы/словаря; для капса ("Kill ANNA") ищем обычное написание.</summary>
        static bool TryNameLookup(string name, Dictionary<string, string> map, out string ru)
        {
            ru = null;
            string v;
            if (map.TryGetValue(name, out v) && IsRuNameValue(v)) { ru = v; return true; }
            bool caps = name.Length >= 2;
            for (int i = 0; i < name.Length && caps; i++)
            {
                char c = name[i];
                if (c >= 'a' && c <= 'z') caps = false;
            }
            if (caps)
            {
                string title = name.Substring(0, 1) + name.Substring(1).ToLowerInvariant();
                if (_nameRu.TryGetValue(title, out ru)) return true;
                if (map.TryGetValue(title, out v) && IsRuNameValue(v)) { ru = v; return true; }
                ru = null;
            }
            return false;
        }

        /// <summary>"Kill &lt;Name&gt;" → "Убить &lt;Name-вин&gt;", "Corpse of &lt;Name&gt;" → "Труп &lt;Name-род&gt;".
        /// Заголовок берётся из словаря ("Kill " / "Corpse of "), имя — из таблицы/словаря; незнакомое имя остаётся как есть.</summary>
        static string NameTemplateTranslate(string text, Dictionary<string, string> map)
        {
            bool kill;
            int p;
            if (text.StartsWith("Kill ", StringComparison.Ordinal)) { kill = true; p = 5; }
            else if (text.StartsWith("Corpse of ", StringComparison.Ordinal)) { kill = false; p = 10; }
            else return null;
            if (text.Length <= p) return null;
            string name = text.Substring(p);
            if (!IsNameToken(name)) return null;
            string ru;
            if (!_nameRu.TryGetValue(name, out ru))
            {
                string v;
                if (IsRuNameInput(name)) ru = name;
                else if (TryNameLookup(name, map, out v)) ru = v;
                else ru = null;
            }
            string head;
            string key = kill ? "Kill " : "Corpse of ";
            if (!map.TryGetValue(key, out head) || head == null) head = "";
            head = head.Trim();
            if (head.Length == 0) head = kill ? "Убить" : "Труп";
            if (ru == null) return head + " " + name;
            string form = DeclineName(ru, !kill);
            if (string.IsNullOrEmpty(form)) return head + " " + name;
            return head + " " + form;
        }

        const string BlueprintPrefix = "Module blueprints: ";

        static string TranslateBlueprintTail(string tail, Dictionary<string, string> map)
        {
            string hit;
            if (map.TryGetValue(tail, out hit) && hit.Length > 0) return hit;
            string trimmed = tail.Trim();
            if (trimmed.Length == 0) return null;
            string lead = tail.Substring(0, tail.Length - tail.TrimStart().Length);
            string trail = tail.Substring(tail.TrimEnd().Length);
            if (trimmed.Length != tail.Length && map.TryGetValue(trimmed, out hit) && hit.Length > 0) return lead + hit + trail;
            // имя вида "Shield Emitter \" (с хвостовым обратным слэшем): переводим ядро, слэш сохраняем
            if (trimmed.Length > 2 && trimmed[trimmed.Length - 1] == '\\')
            {
                string core = trimmed.Substring(0, trimmed.Length - 1).TrimEnd();
                string after = trimmed.Substring(core.Length);
                if (core.Length > 0 && map.TryGetValue(core, out hit) && hit.Length > 0) return lead + hit + after + trail;
            }
            // имя капсом ("PLASMA TURRET") — ищем обычное написание
            if (LooksAllCaps(trimmed))
            {
                string title = trimmed.Substring(0, 1) + trimmed.Substring(1).ToLowerInvariant();
                if (map.TryGetValue(title, out hit) && hit.Length > 0) return lead + hit.ToUpperInvariant() + trail;
            }
            // эвристики только если не остаётся латинских слов; иначе хвост останется как есть
            string fb = null;
            try { fb = WordFallbackTranslate(trimmed); } catch { }
            if (fb != null && fb.Length > 0 && fb != trimmed && HasCyrillic(fb) && !HasLatinWord(fb)) return lead + fb + trail;
            string sp = null;
            try { sp = SpliceTranslate(trimmed); } catch { }
            if (sp != null && sp.Length > 0 && sp != trimmed && HasCyrillic(sp) && !HasLatinWord(sp)) return lead + sp + trail;
            return null;
        }

        /// <summary>"Module blueprints: &lt;name&gt;" → "Чертежи модулей: &lt;переведённое имя&gt;".
        /// Заголовок берётся из словарного ключа "Module blueprints: "; хвост переводится как отдельная строка
        /// (exact / trim / WordFallback / splice); неизвестный хвост остаётся как есть.</summary>
        static string BlueprintTranslate(string text, Dictionary<string, string> map)
        {
            if (text == null || text.Length <= BlueprintPrefix.Length || !text.StartsWith(BlueprintPrefix, StringComparison.Ordinal)) return null;
            string tail = text.Substring(BlueprintPrefix.Length);
            if (tail.Trim().Length == 0) return null;
            if (HasCyrillic(tail)) return null;
            string tr = TranslateBlueprintTail(tail, map);
            if (tr == null || tr.Length == 0) tr = tail;   // неизвестное имя модуля оставляем как есть
            string head;
            if (!map.TryGetValue(BlueprintPrefix, out head) || string.IsNullOrEmpty(head)) head = "Чертежи модулей:";
            head = head.Trim();
            if (head.Length == 0) head = "Чертежи модулей:";
            if (head[head.Length - 1] != ':') head += ":";
            return head + " " + tr;
        }

        static string PatternTranslate(string text, Dictionary<string, string> map)
        {
            if (text == null || text.Length < 6) return null;
            string r = BlueprintTranslate(text, map);
            if (r != null) return r;
            return NameTemplateTranslate(text, map);
        }

        [ThreadStatic] static bool _composed;

        // ---- procedural board missions (SPMissionGenerator) ----
        // The game assembles taxi/cargo orders from raw English pieces, numbers and enum ids.
        // Generic fragment splicing cannot inflect these, so render complete, checked Russian sentences.
        static readonly Regex _procTaxi = new Regex(@"^Deliver (\d+) (poor |fancy |executive |VIP )?(passenger|passengers) safely to ([a-z_]+) and you will receive (\d+) credits plus a bonus amount for all amenities you are able to provide\. These passengers require (\d+) beds of at least ([0-9]+(?:\.[0-9]+)?) quality\.$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex _procCargo = new Regex(@"^Deliver (\d+) (.+) \((\d+) cargo slots\) to ([a-z_]+) and you will receive (\d+) credits\.$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly Regex _procShipment = new Regex(@"^Shipment of (.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        static readonly string[] _ruAccNumeral = { "", "одного", "двух", "трёх", "четырёх", "пять", "шесть", "семь", "восемь", "девять" };
        static readonly Dictionary<string, string> _ruMissionDest = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "independent_trade", "в Независимый торговый узел" },
            { "farm", "на ферму" },
            { "iron_mine", "на железный рудник" },
            { "smelter", "на плавильню" },
            { "factory", "на фабрику" },
            { "shipyard", "на верфь" },
            { "habitat", "в жилой модуль" },
            { "parts_factory", "на завод деталей" },
            { "gold_mine", "на золотой рудник" },
            { "titanium_mine", "на титановый рудник" },
            { "refinery", "на перерабатывающий завод" },
            { "alloy_smelter", "на завод сплавов" },
            { "materials_factory", "на завод материалов" },
            { "materials_lab", "в лабораторию материалов" },
            { "electronics_lab", "в лабораторию электроники" },
            { "mega_mall", "в мегамолл" },
            { "goods_factory_a", "на фабрику товаров A" },
            { "goods_factory_b", "на фабрику товаров B" },
            { "goods_factory_c", "на фабрику товаров C" },
            { "pirates_cove", "в пиратскую бухту" },
            { "goo_factory", "на завод слизи" },
            { "fake_mp_node", "на фиктивный узел" },
            { "sp_home_base", "на домашнюю базу" }
        };

        static string RuPassengerAccusative(string cls, int n)
        {
            if (n < 1 || n > 9) return null;
            string one = n == 1 ? "пассажира" : "пассажиров";
            string adj;
            switch (cls)
            {
                case "poor ": adj = n == 1 ? "бедного " : "бедных "; break;
                case "fancy ": adj = n == 1 ? "шикарного " : "шикарных "; break;
                case "executive ": adj = n == 1 ? "делового " : "деловых "; break;
                case "VIP ": adj = n == 1 ? "VIP-" : "VIP-"; break;
                case "": adj = ""; break;
                default: return null;
            }
            return _ruAccNumeral[n] + " " + adj + one;
        }

        static string RuCreditWord(ulong n)
        {
            ulong mod100 = n % 100u, mod10 = n % 10u;
            if (mod100 >= 11u && mod100 <= 14u) return "кредитов";
            if (mod10 == 1u) return "кредит";
            if (mod10 >= 2u && mod10 <= 4u) return "кредита";
            return "кредитов";
        }

        static string RuCargoSlotWord(int n)
        {
            int mod100 = n % 100, mod10 = n % 10;
            if (mod100 >= 11 && mod100 <= 14) return "грузовых слотов";
            if (mod10 == 1) return "грузовой слот";
            if (mod10 >= 2 && mod10 <= 4) return "грузовых слота";
            return "грузовых слотов";
        }

        static string RuLowerFirst(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        /// <summary>Translates the two runtime-built mission descriptions and cargo shipment titles; null for everything else.</summary>
        static string ProceduralMissionTranslate(string text)
        {
            var map = _map;
            if (map == null || string.IsNullOrEmpty(text)) return null;
            try
            {
                if (text.StartsWith("Shipment of ", StringComparison.Ordinal))
                {
                    var ms = _procShipment.Match(text);
                    if (!ms.Success) return null;
                    string item;
                    if (!map.TryGetValue(ms.Groups[1].Value, out item)) return null;
                    item = item.Trim();
                    if (item.Length == 0) return null;
                    return "Груз: " + RuLowerFirst(item);
                }
                if (!text.StartsWith("Deliver ", StringComparison.Ordinal)) return null;
                var mt = _procTaxi.Match(text);
                if (mt.Success)
                {
                    int n;
                    if (!int.TryParse(mt.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out n)) return null;
                    string pax = RuPassengerAccusative(mt.Groups[2].Value, n);
                    if (pax == null) return null;
                    string dest;
                    if (!_ruMissionDest.TryGetValue(mt.Groups[4].Value, out dest)) return null;
                    ulong credits;
                    if (!ulong.TryParse(mt.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out credits)) return null;
                    return "Доставьте " + pax + " " + dest + " и получите " + mt.Groups[5].Value + " " + RuCreditWord(credits) +
                        " плюс доплату за все удобства, которые сможете предоставить. Требуется спальных мест: " + mt.Groups[6].Value +
                        ", с качеством не ниже " + mt.Groups[7].Value + ".";
                }
                var mc = _procCargo.Match(text);
                if (mc.Success)
                {
                    string item;
                    if (!map.TryGetValue(mc.Groups[2].Value, out item)) return null;
                    item = item.Trim();
                    if (item.Length == 0) return null;
                    string dest;
                    if (!_ruMissionDest.TryGetValue(mc.Groups[4].Value, out dest)) return null;
                    int slots;
                    if (!int.TryParse(mc.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out slots)) return null;
                    ulong credits;
                    if (!ulong.TryParse(mc.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out credits)) return null;
                    return "Доставьте груз " + dest + ": " + RuLowerFirst(item) + " — " + mc.Groups[1].Value + " ед. (" + mc.Groups[3].Value + " " + RuCargoSlotWord(slots) + "). Награда: " + mc.Groups[5].Value + " " + RuCreditWord(credits) + ".";
                }
            }
            catch { }
            return null;
        }

        // ---- crafting recipe tooltips (CraftingOption.makeToolTip) ----
        // "Input:" is assembled from InventoryItemType.ToString(), so generic fragment splicing would
        // either leave raw snake_case names or lose the explicit line breaks. Translate both blocks line by line.
        static string RuRecipeBlock(string body, out int translated)
        {
            translated = 0;
            string[] rows = body.Split('\n');
            var sb = new StringBuilder(body.Length + 32);
            for (int i = 0; i < rows.Length; i++)
            {
                string row = rows[i];
                if (row.Length > 0)
                {
                    int sep = row.LastIndexOf(" x", StringComparison.Ordinal);
                    int count;
                    if (sep > 0 && int.TryParse(row.Substring(sep + 2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out count))
                    {
                        string key = row.Substring(0, sep);
                        string ru;
                        if (_map.TryGetValue(key, out ru) && !string.IsNullOrEmpty(ru))
                        {
                            row = ru.Trim() + " x" + row.Substring(sep + 2);
                            translated++;
                        }
                    }
                }
                sb.Append(row);
                if (i < rows.Length - 1) sb.Append('\n');
            }
            return sb.ToString();
        }

        static string CraftingTooltipTranslate(string text)
        {
            const string inMark = "\nInput: ";
            const string outMark = "\nOutput: ";
            bool atStart = text.StartsWith("Input: ", StringComparison.Ordinal);
            int inAt = atStart ? 0 : text.IndexOf(inMark, StringComparison.Ordinal);
            if (inAt < 0) return null;
            int inBodyAt = atStart ? "Input: ".Length : inAt + inMark.Length;
            int outAt = text.IndexOf(outMark, inBodyAt, StringComparison.Ordinal);
            if (outAt < 0) return null;
            string inBody = text.Substring(inBodyAt, outAt - inBodyAt);
            string outBody = text.Substring(outAt + outMark.Length);
            int nIn, nOut;
            string inRu = RuRecipeBlock(inBody, out nIn);
            string outRu = RuRecipeBlock(outBody, out nOut);
            if (nIn == 0 && nOut == 0) return null;
            string desc = atStart ? "" : text.Substring(0, inAt);
            string descRu = desc.Length == 0 ? "" : T(desc);
            _composed = false;
            string inLabel, outLabel;
            if (!_map.TryGetValue("Input: ", out inLabel) || string.IsNullOrEmpty(inLabel)) inLabel = "Ввод: ";
            if (!_map.TryGetValue("Output: ", out outLabel) || string.IsNullOrEmpty(outLabel)) outLabel = "Выход: ";
            return descRu + "\n" + inLabel + inRu + "\n" + outLabel + outRu;
        }

        static string TCore(string text)
        {
            if (Disable || Raw || !Enabled || string.IsNullOrEmpty(text)) return text;
            _composed = false;
            try
            {
                Ensure();
                var map = _map;
                if (map.Count == 0) return text;
                if (text.IndexOf("\nInput: ", StringComparison.Ordinal) >= 0 || text.StartsWith("Input: ", StringComparison.Ordinal))
                {
                    string recipe = null;
                    try { recipe = CraftingTooltipTranslate(text); } catch { }
                    if (recipe != null && recipe.Length > 0 && recipe != text)
                    {
                        Hits++;
                        if (DebugHits) LogHit("RECIPE: " + text.Length, "crafting tooltip");
                        return recipe;
                    }
                }
                if (text.Length <= 1600 && (text[0] == 'D' || text[0] == 'S'))
                {
                    string mission = null;
                    try { mission = ProceduralMissionTranslate(text); } catch { }
                    if (mission != null && mission.Length > 0 && mission != text)
                    {
                        Hits++;
                        if (DebugHits) LogHit("MISSION: " + text, mission);
                        return mission;
                    }
                }
                if (!HasCyrillic(text) && HasKeySlot(text))
                {
                    string tpl = null;
                    try { tpl = TemplateTranslate(text); } catch { }
                    if (tpl != null && tpl.Length > 0 && tpl != text) { Hits++; _composed = true; if (DebugHits) LogHit("TPL: " + text, tpl); return tpl; }
                }
                string hit;
                if (map.TryGetValue(text, out hit))
                {
                    Hits++;
                    if (DebugHits && Hits <= 5000) LogHit(text, hit);
                    return MirrorEdges(text, hit);
                }
                string wh = null;
                try { wh = WhisperTranslate(text); } catch { }
                if (wh != null && wh.Length > 0 && wh != text)
                {
                    Hits++;
                    if (DebugHits) LogHit("WH: " + text, wh);
                    return wh;   // _composed = false: имя и текст сообщения не трогаем PostFix'ом
                }
                string pt = null;
                try { pt = PatternTranslate(text, map); } catch { }
                if (pt != null && pt.Length > 0 && pt != text)
                {
                    Hits++; _composed = true;
                    if (DebugHits) LogHit("PT: " + text, pt);
                    return pt;
                }
                if (!HasCyrillic(text))
                {
                    string md = null;
                    try { md = MapDebugTranslate(text); } catch { }
                    if (md != null && md.Length > 0 && md != text) { Hits++; _composed = true; if (DebugHits) LogHit("MAP: " + text, md); return md; }
                }
                if (LooksLikeCode(text))
                {
                    // Динамические отладочные/справочные строки ("Terrain generated for grid - {X:314 Y:-187}")
                    // не должны отменять длинный известный префикс из словаря.
                    string pf = null;
                    try { pf = PrefixTranslate(text); } catch { }
                    if (pf != null && pf.Length > 0 && pf != text) { Hits++; _composed = true; if (DebugHits) LogHit("PFX: " + text, pf); return pf; }
                    return text;
                }
                string trimmed = text.Trim();
                if (trimmed.Length > 0 && trimmed.Length != text.Length && map.TryGetValue(trimmed, out hit))
                {
                    int lead = 0;
                    while (lead < text.Length && char.IsWhiteSpace(text[lead])) lead++;
                    int tail = 0;
                    while (tail < text.Length && char.IsWhiteSpace(text[text.Length - 1 - tail])) tail++;
                    Hits++;
                    return text.Substring(0, lead) + hit + text.Substring(text.Length - tail);
                }
                if (LooksAllCaps(text))
                {
                    string title = text.Substring(0, 1) + text.Substring(1).ToLowerInvariant();
                    if (map.TryGetValue(title, out hit)) { Hits++; _composed = true; if (DebugHits) LogHit("CAPS: " + text, hit); return hit.ToUpperInvariant(); }
                    if (map.TryGetValue(text.ToLowerInvariant(), out hit)) { Hits++; _composed = true; if (DebugHits) LogHit("CAPS2: " + text, hit); return hit.ToUpperInvariant(); }
                }
                if (!HasCyrillic(text))
                {
                    string un = null;
                    try { un = UnitTranslate(text); } catch { }
                    if (un != null && un != text) { Hits++; _composed = true; if (DebugHits) LogHit("UNIT: " + text, un); return un; }
                }
                if (!HasCyrillic(text) && text.IndexOf('\n') >= 0)
                {
                    string joined = null;
                    try
                    {
                        var jb = new StringBuilder(text.Length);
                        bool gap = false;
                        for (int i = 0; i < text.Length; i++)
                        {
                            char c = text[i];
                            if (char.IsWhiteSpace(c)) { gap = true; continue; }
                            if (gap && jb.Length > 0) jb.Append(' ');
                            gap = false;
                            jb.Append(c);
                        }
                        joined = jb.ToString();
                    }
                    catch { joined = null; }
                    if (!string.IsNullOrEmpty(joined))
                    {
                        if (map.TryGetValue(joined, out hit)) { Hits++; return hit; }
                        string js = null;
                        try { js = SpliceTranslate(joined); } catch { }
                        if (js != null && js.Length > 0 && js != joined) { Hits++; _composed = true; Fallbacks++; if (DebugHits) LogHit("JS: " + joined, js); return js; }
                    }
                }
                if (!HasCyrillic(text))
                {
                    string kp = null;
                    try { kp = KeyPrefixTranslate(text); } catch { }
                    if (kp != null && kp.Length > 0 && kp != text) { Hits++; if (DebugHits) LogHit("KP: " + text, kp); return kp; }
                }
                if (!HasCyrillic(text))
                {
                    string bd = null;
                    try { bd = BadgeTranslate(text); } catch { }
                    if (bd != null) { Hits++; if (DebugHits) LogHit("BD: " + text, bd); return bd; }
                    string bc = null;
                    try { bc = BadgeCompose(text); } catch { }
                    if (bc != null && bc.Length > 0 && bc != text) { Hits++; _composed = true; if (DebugHits) LogHit("BC: " + text, bc); return bc; }
                    string sp = null;
                    try { sp = SpliceTranslate(text); } catch { }
                    if (sp != null && sp.Length > 0 && sp != text) { Hits++; _composed = true; Fallbacks++; if (DebugHits) LogHit("SP: " + text, sp); return sp; }
                }
                Misses++;
                if (PrefixMatch && !HasCyrillic(text))
                {
                    string pfx = null;
                    try { pfx = PrefixTranslate(text); } catch { }
                    if (pfx != null && pfx.Length > 0 && pfx != text) { Hits++; _composed = true; Fallbacks++; if (DebugHits) LogHit("PF: " + text, pfx); return pfx; }
                }
                if (WordFallback && !HasCyrillic(text) && text.IndexOf('\n') < 0 && text.Length <= 160)
                {
                    string fb = null;
                    try { fb = WordFallbackTranslate(text); } catch { }
                    if (fb != null && fb.Length > 0 && fb != text) { Hits++; _composed = true; Fallbacks++; if (DebugHits) LogHit("FB: " + text, fb); return fb; }
                }
                if (LogMissing && HasLatinWord(text) && !HasCyrillic(text) && !LooksLikePath(text)) { Log(text); TraceMissing(text); }
            }
            catch { }
            return text;
        }

        static readonly HashSet<string> _hitLogged = new HashSet<string>(StringComparer.Ordinal);
        static void LogHit(string src, string dst)
        {
            try
            {
                lock (_hitLogged)
                {
                    if (_hitLogged.Count > 4000) return;
                    if (!_hitLogged.Add(src)) return;
                }
                string dir = LogDir();
                File.AppendAllText(Path.Combine(dir, "translation_hits.txt"), src.Replace("\r", " ").Replace("\n", "\\n") + " => " + dst + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        static bool HasCyrillic(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u0400' && c <= '\u04FF') return true;
            }
            return false;
        }

        static void Log(string text)
        {
            try
            {
                lock (_lock)
                {
                    if (_logged.Count > 20000) return;
                    if (!_logged.Add(text)) return;
                    if (_log == null)
                    {
                        string dir = LogDir();
                        try { Directory.CreateDirectory(dir); } catch { dir = BaseDir(); }
                        _log = new StreamWriter(Path.Combine(dir, "untranslated.txt"), true, new UTF8Encoding(false));
                        _log.AutoFlush = true;
                    }
                    _log.WriteLine(text.Replace("\r", " ").Replace("\n", "\\n"));
                }
            }
            catch { }
        }

        /// <summary>Entry point usable from a patched assembly / manual call.</summary>
        public static void Reload()
        {
            lock (_lock) { _ready = false; }
            Ensure();
        }

        public static int Count { get { Ensure(); return _map == null ? 0 : _map.Count; } }
    }
}
