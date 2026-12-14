using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyFrame.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public int ConfigVersion { get; set; } = 0;

        public string ModsUrl { get; set; } = "https://cdn.jsdelivr.net/gh/Jellyfin-PG/JellyFrame-Resources@main/mods.v2.json";

        public List<string> EnabledMods { get; set; } = new List<string>();

        public string CachedMods { get; set; } = string.Empty;

        public string ModVars { get; set; } = "{}";

        public string ThemesUrl { get; set; } = "https://cdn.jsdelivr.net/gh/Jellyfin-PG/JellyFrame-Resources@main/themes.v2.json";

        public string ActiveTheme { get; set; } = string.Empty;

        public string CachedThemes { get; set; } = string.Empty;

        public string ThemeVars { get; set; } = "{}";

        public string AutomationsJson { get; set; } = "[]";

        public bool UseLoomInjector { get; set; } = false;

        public bool DebugLogging { get; set; } = false;

        public string AiProvider { get; set; } = "none";

        public string AiModel { get; set; } = string.Empty;

        public string AiCustomBaseUrl { get; set; } = string.Empty;

        public string AiApiKeyEncrypted { get; set; } = string.Empty;
    }
}
