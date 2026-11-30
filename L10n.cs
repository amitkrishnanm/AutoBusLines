using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Colossal;
using Game.SceneFlow;
using Newtonsoft.Json;

namespace AutoBusLines
{
    /// <summary>
    /// Loads translations from the embedded l10n/&lt;locale&gt;.json files and registers them
    /// with the game's localization manager. To add a language, drop a new JSON file
    /// (named after a game locale id, e.g. "de-DE.json") into the l10n folder.
    ///
    /// Keys starting with "Settings." are mapped onto the game's Options UI locale ids;
    /// all other keys ("AutoBusLines.UI.*", "AutoBusLines.Status.*") are registered as-is.
    /// </summary>
    public static class L10n
    {
        private const string ResourcePrefix = "AutoBusLines.l10n.";
        private const string ResourceSuffix = ".json";

        public static void Register(Setting setting)
        {
            var manager = GameManager.instance?.localizationManager;
            if (manager == null) return;

            var assembly = Assembly.GetExecutingAssembly();
            foreach (var resourceName in assembly.GetManifestResourceNames())
            {
                if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal) ||
                    !resourceName.EndsWith(ResourceSuffix, StringComparison.Ordinal))
                    continue;

                string localeId = resourceName.Substring(
                    ResourcePrefix.Length,
                    resourceName.Length - ResourcePrefix.Length - ResourceSuffix.Length);

                var entries = Load(assembly, resourceName);
                if (entries == null || entries.Count == 0) continue;

                manager.AddSource(localeId, new LocaleSource(setting, entries));
                Mod.log.Info($"Registered localization '{localeId}' ({entries.Count} entries).");
            }
        }

        private static Dictionary<string, string> Load(Assembly assembly, string resourceName)
        {
            try
            {
                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null) return null;
                    using (var reader = new StreamReader(stream))
                    {
                        return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error($"Failed to load localization resource {resourceName}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Translate a key using the game's active language, falling back to the English text.
        /// Placeholders {0}, {1}... are filled with <paramref name="args"/>.
        /// </summary>
        public static string T(string key, string fallback, params object[] args)
        {
            string text = fallback;
            try
            {
                var dict = GameManager.instance?.localizationManager?.activeDictionary;
                if (dict != null && dict.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
                    text = value;
            }
            catch
            {
                // Localization not ready yet; use fallback.
            }

            if (args == null || args.Length == 0) return text;
            try
            {
                return string.Format(text, args);
            }
            catch (FormatException)
            {
                return string.Format(fallback, args);
            }
        }

        /// <summary>Shorthand for status/progress messages ("AutoBusLines.Status.*").</summary>
        public static string Status(string key, string fallback, params object[] args)
            => T("AutoBusLines.Status." + key, fallback, args);

        private class LocaleSource : IDictionarySource
        {
            private readonly Setting m_Setting;
            private readonly Dictionary<string, string> m_Entries;

            public LocaleSource(Setting setting, Dictionary<string, string> entries)
            {
                m_Setting = setting;
                m_Entries = entries;
            }

            public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
            {
                foreach (var kv in m_Entries)
                {
                    string id = MapKey(kv.Key);
                    if (id != null)
                        yield return new KeyValuePair<string, string>(id, kv.Value);
                }
            }

            private string MapKey(string key)
            {
                switch (key)
                {
                    case "Settings.Title": return m_Setting.GetSettingsLocaleID();
                    case "Settings.Tab.Main": return m_Setting.GetOptionTabLocaleID(Setting.kSection);
                    case "Settings.Group.HowToUse": return m_Setting.GetOptionGroupLocaleID(Setting.kHowToUseGroup);
                    case "Settings.Group.Version": return m_Setting.GetOptionGroupLocaleID(Setting.kVersionGroup);
                    case "Settings.HowToUse.Label": return m_Setting.GetOptionLabelLocaleID(nameof(Setting.HowToUse));
                    case "Settings.ModVersion.Label": return m_Setting.GetOptionLabelLocaleID(nameof(Setting.ModVersion));
                    case "Settings.ModVersion.Desc": return m_Setting.GetOptionDescLocaleID(nameof(Setting.ModVersion));
                }
                return key.StartsWith("Settings.", StringComparison.Ordinal) ? null : key;
            }

            public void Unload()
            {
            }
        }
    }
}
