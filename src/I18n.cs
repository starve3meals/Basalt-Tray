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
    /// 零外部依赖的线程安全双语本地化内核，支持系统语种自动判定、本地偏好覆盖与运行时无重启热切换。
    /// </summary>
    internal static class I18n
    {
        private static int currentLang;

        static I18n()
        {
            string saved = TryReadLanguageFile(Path.Combine(Paths.Home, "language.txt"));
            string envLang = null;
            try { envLang = Environment.GetEnvironmentVariable("BASALT_LANG"); }
            catch (Exception) { }
            string sysCulture = null;
            try { sysCulture = CultureInfo.CurrentUICulture.Name; }
            catch (Exception) { }
            UiLanguage initial = ResolveInitialLanguage(saved, Paths.ConfiguredLanguage, envLang, sysCulture);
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

        /// <summary>按当前生效语言返回对应的简体中文或英文字符串。</summary>
        internal static string T(string zh, string en)
        {
            return Volatile.Read(ref currentLang) == 1 ? en : zh;
        }

        /// <summary>将语言枚举格式化为标准 BCP-47 标签（`zh-CN` 或 `en-US`）。</summary>
        internal static string Code(UiLanguage language)
        {
            return language == UiLanguage.EnUs ? "en-US" : "zh-CN";
        }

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

        /// <summary>
        /// 解析候选语言标识字符串（支持 `zh`、`zh-CN`、`zh-Hans`、`en`、`en-US` 等写法）。
        /// </summary>
        internal static bool TryParseLanguage(string raw, out UiLanguage language)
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
        internal static UiLanguage DetectSystemLanguage(string uiCultureName)
        {
            if (!String.IsNullOrWhiteSpace(uiCultureName) &&
                uiCultureName.Trim().StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return UiLanguage.ZhCn;
            return UiLanguage.EnUs;
        }

        /// <summary>
        /// 按 `language.txt` ＞ `paths.json (language)` ＞ `BASALT_LANG` ＞ Windows UI Culture 优先级解析初始语言。
        /// </summary>
        internal static UiLanguage ResolveInitialLanguage(
            string savedPreference,
            string pathsJsonLanguage,
            string envLang,
            string systemUiCultureName)
        {
            UiLanguage resolved;
            if (TryParseLanguage(savedPreference, out resolved)) return resolved;
            if (TryParseLanguage(pathsJsonLanguage, out resolved)) return resolved;
            if (TryParseLanguage(envLang, out resolved)) return resolved;
            return DetectSystemLanguage(systemUiCultureName);
        }

        internal static string TryReadLanguageFile(string filePath)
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
}
