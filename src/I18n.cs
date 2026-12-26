using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace BasaltTray
{
    /// <summary>
    /// 表示托盘界面、系统悬停提示与诊断消息支持的显示语言。
    /// </summary>
    internal enum UiLanguage
    {
        ZhCn = 0,
        EnUs = 1
    }

    /// <summary>
    /// 纯无状态、无静态构造函数的语言标签解析工具，供 `Paths` 在静态初始化阶段安全调用，杜绝 `.cctor` 循环依赖。
    /// </summary>
    internal static class LanguageTag
    {
        /// <summary>将语言枚举格式化为标准 BCP-47 标签（`zh-CN` 或 `en-US`）。</summary>
        internal static string Code(UiLanguage language)
        {
            return language == UiLanguage.EnUs ? "en-US" : "zh-CN";
        }

        /// <summary>
        /// 解析候选语言标识字符串（支持 `zh`、`zh-CN`、`zh-Hans`、`en`、`en-US` 等写法）。
        /// </summary>
        internal static bool TryParse(string raw, out UiLanguage language)
        {
            language = UiLanguage.ZhCn;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string token = raw.Trim();
            if (token.Length > 32) return false;
            for (int i = 0; i < token.Length; i++)
                if (Char.IsControl(token[i])) return false;

            string lower = token.ToLowerInvariant().Replace('_', '-');
            if (lower == "zh" || lower == "cn" || lower == "chinese" ||
                lower.StartsWith("zh-", StringComparison.Ordinal))
            {
                language = UiLanguage.ZhCn;
                return true;
            }
            if (lower == "en" || lower == "english" ||
                lower.StartsWith("en-", StringComparison.Ordinal))
            {
                language = UiLanguage.EnUs;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 根据操作系统 UI Culture 名称判定默认语言：`zh*` 默认简体中文，其余所有国际语种默认 English。
        /// </summary>
        internal static UiLanguage DetectSystem(string uiCultureName)
        {
            if (!String.IsNullOrWhiteSpace(uiCultureName) &&
                uiCultureName.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return UiLanguage.ZhCn;
            return UiLanguage.EnUs;
        }

        /// <summary>
        /// 按 `language.txt` ＞ `paths.json (language)` ＞ `BASALT_LANG` ＞ Windows UI Culture 优先级解析初始语言。
        /// </summary>
        internal static UiLanguage ResolveInitial(
            string savedPreference,
            string pathsJsonLanguage,
            string envLang,
            string systemUiCultureName)
        {
            UiLanguage resolved;
            if (TryParse(savedPreference, out resolved)) return resolved;
            if (TryParse(pathsJsonLanguage, out resolved)) return resolved;
            if (TryParse(envLang, out resolved)) return resolved;
            return DetectSystem(systemUiCultureName);
        }

        internal static string TryReadFile(string filePath)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
                var info = new FileInfo(filePath);
                if (info.Length <= 0 || info.Length > 256 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;
                return File.ReadAllText(filePath, Encoding.UTF8).Trim();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 零外部依赖的线程安全双语本地化内核（单向依赖已完整初始化的 `Paths` 与 `LanguageTag`）。
    /// </summary>
    internal static class I18n
    {
        private const int RingCapacity = 96;
        private static int currentLang;
        private static readonly object RingSync = new object();
        private static readonly string[] RingZh = new string[RingCapacity];
        private static readonly string[] RingEn = new string[RingCapacity];
        private static int ringCursor;

        static I18n()
        {
            string saved = LanguageTag.TryReadFile(Path.Combine(Paths.Home, "language.txt"));
            string envLang = null;
            try { envLang = Environment.GetEnvironmentVariable("BASALT_LANG"); }
            catch (Exception) { }
            string sysCulture = null;
            try { sysCulture = CultureInfo.CurrentUICulture.Name; }
            catch (Exception) { }
            UiLanguage initial = LanguageTag.ResolveInitial(saved, Paths.ConfiguredLanguage, envLang, sysCulture);
            Interlocked.Exchange(ref currentLang, initial == UiLanguage.EnUs ? 1 : 0);
        }

        /// <summary>获取当前生效的界面语言。</summary>
        internal static UiLanguage Current
        {
            get { return Volatile.Read(ref currentLang) == 1 ? UiLanguage.EnUs : UiLanguage.ZhCn; }
        }

        /// <summary>指示当前生效语言是否为英文（en-US）。</summary>
        internal static bool IsEnglish
        {
            get { return Volatile.Read(ref currentLang) == 1; }
        }

        /// <summary>按当前生效语言返回对应的简体中文或英文字符串，并登记至定长环形表以支持热切换时重本地化在途错误或提示。</summary>
        internal static string T(string zh, string en)
        {
            RememberPair(zh, en);
            return Volatile.Read(ref currentLang) == 1 ? en : zh;
        }

        private static void RememberPair(string zh, string en)
        {
            if (String.IsNullOrEmpty(zh) || String.IsNullOrEmpty(en) || String.Equals(zh, en, StringComparison.Ordinal))
                return;
            lock (RingSync)
            {
                int prev = (ringCursor - 1 + RingCapacity) % RingCapacity;
                if (String.Equals(RingZh[prev], zh, StringComparison.Ordinal) &&
                    String.Equals(RingEn[prev], en, StringComparison.Ordinal))
                    return;
                for (int i = 0; i < RingCapacity; i++)
                {
                    if (String.Equals(RingZh[i], zh, StringComparison.Ordinal))
                    {
                        RingEn[i] = en;
                        return;
                    }
                }
                RingZh[ringCursor] = zh;
                RingEn[ringCursor] = en;
                ringCursor = (ringCursor + 1) % RingCapacity;
            }
        }

        /// <summary>
        /// 将在途缓存的动态诊断、失败原因或警告文本按当前生效语言即时互译（包含冒号拼接的父子异常前缀）。
        /// </summary>
        internal static string RelocalizeText(string text)
        {
            if (String.IsNullOrEmpty(text)) return text;
            bool toEn = IsEnglish;
            lock (RingSync)
            {
                string direct = LookupLocked(text, toEn);
                if (direct != null) return direct;

                // 兼容「前缀：子异常」与 "Prefix: inner" 组合消息的递归分段互译
                string[] seps = toEn ? new[] { "：", ": " } : new[] { ": ", "：" };
                for (int s = 0; s < seps.Length; s++)
                {
                    string sep = seps[s];
                    int at = text.IndexOf(sep, StringComparison.Ordinal);
                    if (at <= 0) continue;
                    string headWithSep = text.Substring(0, at + sep.Length);
                    string headOnly = text.Substring(0, at);
                    string tail = text.Substring(at + sep.Length);
                    string mappedTail = LookupLocked(tail, toEn) ?? tail;

                    string mappedHeadWithSep = LookupLocked(headWithSep, toEn);
                    if (mappedHeadWithSep != null)
                        return mappedHeadWithSep + mappedTail;

                    string mappedHeadOnly = LookupLocked(headOnly, toEn);
                    if (mappedHeadOnly != null)
                        return mappedHeadOnly + (toEn ? ": " : "：") + mappedTail;
                }
            }
            return text;
        }

        private static string LookupLocked(string source, bool toEn)
        {
            for (int i = 0; i < RingCapacity; i++)
            {
                string z = RingZh[i];
                if (z == null) continue;
                string e = RingEn[i];
                if (toEn)
                {
                    if (String.Equals(z, source, StringComparison.Ordinal)) return e;
                    if (String.Equals(e, source, StringComparison.Ordinal)) return e;
                }
                else
                {
                    if (String.Equals(e, source, StringComparison.Ordinal)) return z;
                    if (String.Equals(z, source, StringComparison.Ordinal)) return z;
                }
            }
            return null;
        }

        internal static string Code(UiLanguage language) { return LanguageTag.Code(language); }
        internal static bool TryParseLanguage(string raw, out UiLanguage language) { return LanguageTag.TryParse(raw, out language); }
        internal static UiLanguage DetectSystemLanguage(string uiCultureName) { return LanguageTag.DetectSystem(uiCultureName); }
        internal static UiLanguage ResolveInitialLanguage(string saved, string pathsJson, string env, string sys)
        {
            return LanguageTag.ResolveInitial(saved, pathsJson, env, sys);
        }
        internal static string TryReadLanguageFile(string filePath) { return LanguageTag.TryReadFile(filePath); }

        /// <summary>线程安全地更新当前内存中的生效语言。</summary>
        internal static void SetCurrent(UiLanguage language)
        {
            Interlocked.Exchange(ref currentLang, language == UiLanguage.EnUs ? 1 : 0);
        }

        /// <summary>在简体中文与英文之间切换当前生效语言，并返回切换后的新语言。</summary>
        internal static UiLanguage Toggle()
        {
            UiLanguage next = IsEnglish ? UiLanguage.ZhCn : UiLanguage.EnUs;
            SetCurrent(next);
            return next;
        }
    }
}
