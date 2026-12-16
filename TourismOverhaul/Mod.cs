using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using TourismOverhaul.Systems;

namespace TourismOverhaul
{
    /// <summary>
    /// Entry point. See docs/TOURISM-DIAGNOSIS.md for the traced defects each system addresses.
    /// </summary>
    public sealed class Mod : IMod
    {
        public const string ModName = "TourismOverhaul";

        public static readonly ILog Log = LogManager.GetLogger(ModName);

        public static TourismOverhaulSetting Settings { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            // The build, not just the name. A copy into the Mods folder while the game is running
            // does nothing until the next start, and several sessions were spent measuring a build
            // that was never loaded. This line says which one is actually running.
            //
            // The file comes from the mod manager, not from Assembly.Location: the game loads mod
            // assemblies from memory, so Location is empty and every build read as "unknown".
            string built = "unknown";

            try
            {
                if (GameManager.instance.modManager.TryGetExecutableAsset(this, out var asset)
                    && !string.IsNullOrEmpty(asset.path))
                {
                    built = System.IO.File.GetLastWriteTime(asset.path).ToString("yyyy-MM-dd HH:mm:ss");
                }
            }
            catch (System.Exception)
            {
                // No readable path for the asset; the name alone is still logged.
            }

            Log.Info($"{ModName}: OnLoad (build of {built})");

            Settings = new TourismOverhaulSetting(this);
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));

            // Every other locale the game ships with. LocaleOverlay fills whatever a locale has not
            // translated from the English source, so a partial translation never leaves a blank
            // label — see Translations.cs for why the long descriptions stay in English.
            foreach (string locale in Translations.SupportedLocales)
            {
                GameManager.instance.localizationManager.AddSource(
                    locale, new LocaleOverlay(Settings, Translations.For(locale, Settings)));
            }

            AssetDatabase.global.LoadSettings(ModName, Settings, new TourismOverhaulSetting(this));

            // Fix A: rewrite the tourist outside-connection split to match what the city has.
            updateSystem.UpdateAt<TouristRoutingSystem>(SystemUpdatePhase.GameSimulation);

            // Fix B: top up arrivals toward a population-scaled target. Also writes the real tourist
            // count into the game's Tourism data (fix D), so it runs after TourismSystem, which
            // resets that count to the game's undercount every 32768 frames.
            updateSystem.UpdateAfter<TouristDemandSystem, Game.Simulation.TourismSystem>(
                SystemUpdatePhase.GameSimulation);

            // Fix E: size tourist wallets against hotel prices, and get hotels built sooner.
            updateSystem.UpdateAt<TouristEconomySystem>(SystemUpdatePhase.GameSimulation);

            // Keep out-of-stock hotels running instead of shutting down entirely.
            //
            // Ordered directly after ProcessingCompanySystem, which is what zeroes the lack of
            // resources factor. Correcting it in the same frame avoids the panel flickering between
            // -100% and the floor.
            updateSystem.UpdateAfter<HotelEfficiencyFloorSystem, Game.Simulation.ProcessingCompanySystem>(
                SystemUpdatePhase.GameSimulation);

            // Thin out cars brought by arriving tourists.
            updateSystem.UpdateAt<TouristCarSystem>(SystemUpdatePhase.GameSimulation);

            // Rehouse guests of closed hotels before the evening eviction sweep runs.
            updateSystem.UpdateAt<TouristRebookSystem>(SystemUpdatePhase.GameSimulation);

            // Fix C: give hotel guests a real, finite length of stay.
            updateSystem.UpdateAt<TouristStaySystem>(SystemUpdatePhase.GameSimulation);

            // Hotel room capacity multiplier. Replaces LodgingProviderSystem when enabled.
            updateSystem.UpdateAt<HotelCapacitySystem>(SystemUpdatePhase.GameSimulation);

            // Sends resident households out of the city on holiday, and counts who is away.
            updateSystem.UpdateAt<ResidentTravelSystem>(SystemUpdatePhase.GameSimulation);

            // Dedicated hotel and motel zones, built from the game's own lodging assets.
            updateSystem.UpdateAt<HotelZoneSystem>(SystemUpdatePhase.GameSimulation);

            // The Passenger Cruise Line tool. Creates its prefab at preload, like the zones above,
            // because prefabs must exist before they are baked into entities.
            updateSystem.UpdateAt<CruiseLineSystem>(SystemUpdatePhase.GameSimulation);

            // Puts a docked cruise ship's passengers ashore and sends them back aboard. Must run
            // before TouristStaySystem, which owns m_LeavingTime for ordinary visitors — a cruise
            // passenger's leaving time is the ship's departure, not a random stay length.
            updateSystem.UpdateBefore<CruiseVoyageSystem, TouristStaySystem>(
                SystemUpdatePhase.GameSimulation);

            // Opening surge for newly built hotels. Must run before TouristDemandSystem reads it.
            updateSystem.UpdateBefore<HotelWelcomeSystem, TouristDemandSystem>(SystemUpdatePhase.GameSimulation);

            // Scrubs the cruise feature's saved entity references just before the game writes
            // them. Registered in the Serialize phase and ordered ahead of SerializerSystem, which
            // is the system that does the writing — Game.Serialization.PreSerialize<T> is the
            // game's own wrapper for exactly this, and calls IPreSerialize on the system it names.
            //
            // Not behind a setting: a reference to a deleted entity is what takes the game down as
            // the file is written, so there is no configuration in which skipping it is acceptable.
            updateSystem.UpdateBefore<
                Game.Serialization.PreSerialize<CruiseVoyageSystem>,
                Game.Serialization.SerializerSystem>(SystemUpdatePhase.Serialize);

            // Publishes our tourism figures to the UI layer for the frontend module. UIUpdate-phase
            // systems run every frame whatever GetUpdateInterval says (UpdateSystem.Update(phase)
            // has no interval check), so both UI systems throttle themselves with UIUpdateState.
            updateSystem.UpdateAt<TourismPanelUISystem>(SystemUpdatePhase.UIUpdate);

            // Sailing time for a selected docked cruise ship. The managed half only — the panel row
            // waits on the module path being pinned from the frontend's discovery log.
            updateSystem.UpdateAt<CruiseDepartureUISystem>(SystemUpdatePhase.UIUpdate);

            // The tourist demand bar. Separate from the panel system because that one refreshes every
            // 512 frames — around eight seconds of real play — and a demand bar that steps every
            // eight seconds does not read as a demand bar. This one refreshes every 256, as
            // CityInfoUISystem does for the native six.
            updateSystem.UpdateAt<TouristDemandUISystem>(SystemUpdatePhase.UIUpdate);


            // Frees rooms held by emptied households, and deletes the households. Without it,
            // availability decays permanently as guests come and go.
            updateSystem.UpdateAt<HotelRoomReclaimSystem>(SystemUpdatePhase.GameSimulation);

            // Sends home tourist parties left sitting in an outside connection with a hotel and
            // nothing to do, which otherwise retry a hopeless leisure trip every few seconds.
            updateSystem.UpdateAt<StrandedVisitorSystem>(SystemUpdatePhase.GameSimulation);

            // Replaces the native tourist target search, whose origin radius of zero strands every
            // arrival that is not standing on a lane. Must run in the simulation phase, in place of
            // TouristFindTargetSystem which it disables.
            updateSystem.UpdateAt<TouristTargetSearchSystem>(SystemUpdatePhase.GameSimulation);

            // Adds the Tourism Finance info view beside the stock Tourism one.
            updateSystem.UpdateAt<TourismFinanceViewSystem>(SystemUpdatePhase.GameSimulation);

            // Gives leisure venues more service capacity, and scales what a visit costs through the
            // game's leisure break-even occupancy (game 1.7).
            updateSystem.UpdateAt<LeisurePricingSystem>(SystemUpdatePhase.GameSimulation);

            // Scales the visitor capacity game 1.7 gives parks and city leisure buildings, sized
            // for base-game tourism, to the volume this mod brings.
            updateSystem.UpdateAt<VisitorCapacitySystem>(SystemUpdatePhase.GameSimulation);

            // Eases cities over-built by the inflated shop capacity of 2.0.1 and earlier back to real
            // capacity over ten in-game days. No longer starts on its own; it only finishes a
            // recovery already in progress in a save.
            updateSystem.UpdateAt<ShopRecoverySystem>(SystemUpdatePhase.GameSimulation);

            // Watches tourist wallets and attributes what leaves them to a category.
            updateSystem.UpdateAt<TouristSpendingLedgerSystem>(SystemUpdatePhase.GameSimulation);

            // Damps a crowded attraction's appeal so visitors spread out, by the game's own visitor
            // count, capacity and occupancy curve, and applies the historic building bonus. Ordered
            // after the game's AttractionSystem, which rewrites every attractiveness value every 256
            // frames — anything written before it would be overwritten before any tourist saw it.
            updateSystem.UpdateAfter<AttractionCrowdingSystem, Game.Simulation.AttractionSystem>(
                SystemUpdatePhase.GameSimulation);

            // Refuses sightseeing trips to a full attraction, or to the one the visitors are already
            // in, and sends them to another. Ordered before TripNeededSystem, at its interval, so it
            // sees each search's answer before the game acts on it.
            updateSystem.UpdateBefore<AttractionCapacitySystem, Game.Simulation.TripNeededSystem>(
                SystemUpdatePhase.GameSimulation);

            // Keeps park visitors circulating instead of freezing on the first spot they reach,
            // which is what turns a busy park into one static pile beside the entrance.
            updateSystem.UpdateAt<ParkVisitorSpreadSystem>(SystemUpdatePhase.GameSimulation);

            // Lists visitors standing in a park or leisure building that game 1.7 leaves off its
            // visitor list: sightseeing tourists, and visitors back from a short errand. Without
            // it a busy park reads 0 visitors.
            updateSystem.UpdateAt<VisitorRegistrationSystem>(SystemUpdatePhase.GameSimulation);

            // Gives historic buildings an attractiveness entry, so a historic district draws visitors
            // without needing a landmark dropped into it. The value itself is applied by
            // AttractionCrowdingSystem after the game recomputes it.
            updateSystem.UpdateAt<HistoricAttractivenessSystem>(SystemUpdatePhase.GameSimulation);

            // Gives visitors a shopping need, so they choose shops over parks. Must run in the
            // simulation phase, before CitizenBehaviorSystem reads the need on its next tick.
            updateSystem.UpdateAt<TouristShoppingSystem>(SystemUpdatePhase.GameSimulation);

            // Opt-in daily breakdown for when tourist numbers misbehave.
            updateSystem.UpdateAt<TourismDiagnosticsSystem>(SystemUpdatePhase.GameSimulation);

            // Optional view feature: a coloured ring for each tourist, found and drawn in one job.
            updateSystem.UpdateBefore<TouristMarkerRenderSystem, Game.Rendering.OverlayRenderSystem>(
                SystemUpdatePhase.Rendering);

            Log.Info($"{ModName}: systems registered");
        }

        public void OnDispose()
        {
            Log.Info($"{ModName}: OnDispose");

            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }
    }
}
