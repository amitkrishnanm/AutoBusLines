using System.Runtime.CompilerServices;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;

[assembly: InternalsVisibleTo("AutoBusLines.Tests")]

namespace AutoBusLines
{
    public class Mod : IMod
    {
        public static ILog log = LogManager.GetLogger($"{nameof(AutoBusLines)}.{nameof(Mod)}").SetShowsErrorsInUI(false);
        public static Setting setting { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            log.Info(nameof(OnLoad));

            if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset))
                log.Info($"Current mod asset at {asset.path}");

            // Load mod settings and register About, Version, and How to Use in Options -> Mod Settings
            setting = new Setting(this);
            setting.RegisterInOptionsUI();
            ModLocalization.RegisterAll(setting);
            AssetDatabase.global.LoadSettings(nameof(AutoBusLines), setting, new Setting(this));

            // Register all AutoBusLines systems in dependency order
            updateSystem.UpdateAt<DepotFinderSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<RoadNetworkScanner>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<RoadDepotAssigner>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<BusLineGenerator>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<BusStopBikeLanePreCompositionSystem, Game.Net.CompositionSelectSystem>(SystemUpdatePhase.Modification3);
            updateSystem.UpdateBefore<AutoBusLinesPreCompositionSystem, Game.Net.CompositionSelectSystem>(SystemUpdatePhase.Modification3);
            updateSystem.UpdateAfter<BusStopBikeLanePostCompositionSystem, Game.Net.CompositionSelectSystem>(SystemUpdatePhase.Modification3);
            updateSystem.UpdateAfter<AutoBusLinesTrafficSyncSystem, Game.Prefabs.NetCompositionSystem>(SystemUpdatePhase.Modification4);
            updateSystem.UpdateBefore<AutoBusLinesTrackPathfindSyncSystem, Game.Routes.WaypointConnectionSystem>(SystemUpdatePhase.Modification5);
            updateSystem.UpdateAt<AutoBusLinesUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateAt<PlanRouteOverlaySystem>(SystemUpdatePhase.Rendering);

            log.Info("AutoBusLines loaded and settings registered to Options UI!");
        }

        public void OnDispose()
        {
            log.Info(nameof(OnDispose));
            if (setting != null)
            {
                setting.UnregisterInOptionsUI();
                setting = null;
            }
        }
    }
}
