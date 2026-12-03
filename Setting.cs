using System;
using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;
using Game.UI.Localization;

namespace AutoBusLines
{
    public enum LineColorMode
    {
        PerStation,
        Random
    }

    public enum StopDensityMode
    {
        Balanced,
        Dense,
        Ultra,
        Low,
        Custom
    }

    [FileLocation(nameof(AutoBusLines))]
    [SettingsUIGroupOrder(kHowToUseGroup, kVersionGroup)]
    [SettingsUIShowGroupName(kHowToUseGroup, kVersionGroup)]
    public class Setting : ModSetting
    {
        public const string kSection = "Main";
        public const string kHowToUseGroup = "HowToUse";
        public const string kVersionGroup = "Version";

        public Setting(IMod mod) : base(mod)
        {
        }

        // ==========================================
        // Settings UI Properties (Options -> Mod Settings)
        // ==========================================

        [SettingsUISection(kSection, kHowToUseGroup)]
        [SettingsUIMultilineText]
        public string HowToUse => string.Empty;

        [SettingsUISection(kSection, kVersionGroup)]
        public string ModVersion => "2.1.4";

        // ==========================================
        // Backend / Custom UI Settings (Persisted to Disk)
        // Hidden from game Options UI via [SettingsUIHidden]
        // ==========================================

        [SettingsUIHidden]
        public bool EnablePlanMode { get; set; } = true;

        [SettingsUIHidden]
        public bool ConnectTransitHubs { get; set; } = false;

        [SettingsUIHidden]
        public bool ExcludeDeadEnds { get; set; } = false;

        [SettingsUIHidden]
        public int DeadEndDistanceThreshold { get; set; } = 300;

        [SettingsUIHidden]
        public bool HighlightDiagnostics { get; set; } = true;

        public static readonly List<string> DiscoveredStopPrefabNames = new List<string>
        {
            "EU_BusStop01",
            "EU_BusStop02",
            "NA_BusStop01",
            "NA_BusStop02",
            "EU_BusStopBicycle01",
            "NA_BusStopBicycle01",
            "Pack7-BusStop01"
        };
        public static readonly Dictionary<string, string> DiscoveredStopPrefabIcons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public static int DiscoveredStopPrefabVersion = 1;

        public struct BusVehicleOptionInfo
        {
            public string Name;
            public string Title;
            public string Icon;
            public int Capacity;
            public bool IsElectric;
            public bool IsSupported;
        }

        public static readonly List<BusVehicleOptionInfo> DiscoveredBusVehicles = new List<BusVehicleOptionInfo>();
        public static int DiscoveredBusVehicleVersion = 1;

        public static int TicketPriceMin = 0;
        public static int TicketPriceMax = 50;
        public static int TicketPriceGameDefault = 8;

        public static int SpacingVersion = 1;
        public static int GetSpacingVersion() => SpacingVersion;

        [SettingsUIHidden]
        public string SelectedStopPrefab { get; set; } = "All";

        /// <summary>
        /// "Default" lets game depots auto-select buses; otherwise comma-separated vehicle prefab names.
        /// </summary>
        [SettingsUIHidden]
        public string SelectedBusVehicles { get; set; } = "Default";

        private int _defaultTicketPrice = 8;

        /// <summary>
        /// Default ticket price applied to bus lines (0 = Free, default 8).
        /// </summary>
        [SettingsUIHidden]
        public int DefaultTicketPrice
        {
            get => _defaultTicketPrice;
            set => _defaultTicketPrice = value < 0 ? 8 : Math.Max(0, value);
        }

        private int _minStopsPerLine = 6;

        [SettingsUIHidden]
        public int MinStopsPerLine
        {
            get => _minStopsPerLine;
            set => _minStopsPerLine = Math.Max(3, value);
        }

        [SettingsUIHidden]
        public int MaxStopsPerLine { get; set; } = 18;

        [SettingsUIHidden]
        public int MaxRouteLength { get; set; } = 15000;

        private LineColorMode _lineColoring = LineColorMode.PerStation;

        [SettingsUIHidden]
        public LineColorMode LineColoring
        {
            get => _lineColoring;
            set
            {
                _lineColoring = value;
                var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
                if (world != null)
                {
                    var generator = world.GetExistingSystemManaged<BusLineGenerator>();
                    generator?.UpdatePlanColors(value);
                    AutoBusLinesUISystem.Instance?.SetColorMode(value == LineColorMode.PerStation ? "perStation" : "random");
                }
            }
        }

        private StopDensityMode _stopDensity = StopDensityMode.Balanced;
        private int _targetStopSpacing = 200;

        [SettingsUIHidden]
        public StopDensityMode StopDensity
        {
            get => _stopDensity;
            set
            {
                _stopDensity = value;
                switch (value)
                {
                    case StopDensityMode.Balanced:
                        _targetStopSpacing = 200;
                        break;
                    case StopDensityMode.Dense:
                        _targetStopSpacing = 120;
                        break;
                    case StopDensityMode.Ultra:
                        _targetStopSpacing = 75;
                        break;
                    case StopDensityMode.Low:
                        _targetStopSpacing = 350;
                        break;
                    case StopDensityMode.Custom:
                        break;
                }
                SpacingVersion++;
            }
        }

        [SettingsUIHidden]
        public int TargetStopSpacing
        {
            get => _targetStopSpacing;
            set
            {
                _targetStopSpacing = value;
                if (_stopDensity != StopDensityMode.Custom)
                {
                    int expected = _stopDensity switch
                    {
                        StopDensityMode.Balanced => 200,
                        StopDensityMode.Dense => 120,
                        StopDensityMode.Ultra => 75,
                        StopDensityMode.Low => 350,
                        _ => -1
                    };
                    if (value != expected)
                    {
                        _stopDensity = StopDensityMode.Custom;
                    }
                }
                SpacingVersion++;
            }
        }

        // Backward compatibility
        [SettingsUIHidden]
        public int MinStopSpacing
        {
            get => TargetStopSpacing;
            set => TargetStopSpacing = value;
        }

        public override void SetDefaults()
        {
            EnablePlanMode = true;
            ConnectTransitHubs = false;
            ExcludeDeadEnds = false;
            DeadEndDistanceThreshold = 300;
            LineColoring = LineColorMode.PerStation;
            SelectedStopPrefab = "All";
            SelectedBusVehicles = "Default";
            DefaultTicketPrice = 8;
            MinStopsPerLine = 6;
            MaxStopsPerLine = 18;
            MaxRouteLength = 15000;
            StopDensity = StopDensityMode.Balanced;
            TargetStopSpacing = 200;
            HighlightDiagnostics = true;
        }
    }
}
