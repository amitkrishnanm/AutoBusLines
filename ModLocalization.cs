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
    /// Loads embedded JSON locale files from <c>locales/&lt;localeId&gt;.json</c> and registers them
    /// with Cities: Skylines II's localization manager.
    /// </summary>
    public static class ModLocalization
    {
        private const string ResourcePrefix = "AutoBusLines.locales.";
        private const string ResourceSuffix = ".json";
        private const string StatusPrefix = "AutoBusLines.Status.";

        public static void RegisterAll(Setting setting)
        {
            var manager = GameManager.instance?.localizationManager;
            if (manager == null)
                return;

            var assembly = Assembly.GetExecutingAssembly();
            foreach (string resourceName in assembly.GetManifestResourceNames())
            {
                if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal) ||
                    !resourceName.EndsWith(ResourceSuffix, StringComparison.Ordinal))
                    continue;

                string localeId = resourceName.Substring(
                    ResourcePrefix.Length,
                    resourceName.Length - ResourcePrefix.Length - ResourceSuffix.Length);

                Dictionary<string, string> entries = LoadJsonResource(assembly, resourceName);
                if (entries == null || entries.Count == 0)
                    continue;

                manager.AddSource(localeId, new JsonLocaleSource(setting, entries));
                Mod.log.Info($"Registered locale '{localeId}' ({entries.Count} strings).");
            }
        }

        public static string Status(string key, string fallback, params object[] args)
        {
            return Translate(StatusPrefix + key, fallback, args);
        }

        public static string Translate(string key, string fallback, params object[] args)
        {
            string template = fallback;
            try
            {
                var activeDict = GameManager.instance?.localizationManager?.activeDictionary;
                if (activeDict != null && activeDict.TryGetValue(key, out string localized) && !string.IsNullOrEmpty(localized))
                {
                    template = localized;
                }
            }
            catch
            {
                // Keep English fallback if activeDictionary isn't initialized yet.
            }

            if (args == null || args.Length == 0)
                return template;

            try
            {
                return string.Format(template, args);
            }
            catch (FormatException)
            {
                return string.Format(fallback, args);
            }
        }

        private static Dictionary<string, string> LoadJsonResource(Assembly assembly, string resourceName)
        {
            try
            {
                using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                        return null;

                    using (var reader = new StreamReader(stream))
                    {
                        return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error($"Failed to load locale resource '{resourceName}': {ex.Message}");
                return null;
            }
        }

        private sealed class JsonLocaleSource : IDictionarySource
        {
            private readonly Setting m_Setting;
            private readonly Dictionary<string, string> m_Entries;

            public JsonLocaleSource(Setting setting, Dictionary<string, string> entries)
            {
                m_Setting = setting;
                m_Entries = entries;
            }

            public IEnumerable<KeyValuePair<string, string>> ReadEntries(
                IList<IDictionaryEntryError> errors,
                Dictionary<string, int> indexCounts)
            {
                foreach (var entry in m_Entries)
                {
                    string mappedKey = ResolveKey(entry.Key);
                    if (mappedKey != null)
                        yield return new KeyValuePair<string, string>(mappedKey, entry.Value);
                }
            }

            private string ResolveKey(string key)
            {
                switch (key)
                {
                    case "Settings.Title":
                        return m_Setting.GetSettingsLocaleID();
                    case "Settings.Tab.Main":
                        return m_Setting.GetOptionTabLocaleID(Setting.kSection);
                    case "Settings.Group.HowToUse":
                        return m_Setting.GetOptionGroupLocaleID(Setting.kHowToUseGroup);
                    case "Settings.Group.Version":
                        return m_Setting.GetOptionGroupLocaleID(Setting.kVersionGroup);
                    case "Settings.HowToUse.Label":
                        return m_Setting.GetOptionLabelLocaleID(nameof(Setting.HowToUse));
                    case "Settings.ModVersion.Label":
                        return m_Setting.GetOptionLabelLocaleID(nameof(Setting.ModVersion));
                    case "Settings.ModVersion.Desc":
                        return m_Setting.GetOptionDescLocaleID(nameof(Setting.ModVersion));
                    default:
                        return key.StartsWith("Settings.", StringComparison.Ordinal) ? null : key;
                }
            }

            public void Unload()
            {
            }
        }
    }
}
