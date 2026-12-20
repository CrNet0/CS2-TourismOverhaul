using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Companies;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Fix B — population-scaled tourist demand.
    ///
    /// Vanilla defect (see docs/TOURISM-DIAGNOSIS.md, Findings 1 and 2):
    /// TourismSystem.GetTargetTourists returns attractiveness * 15 below 100, and city
    /// attractiveness is itself logistic-capped at 100, so the target is a flat 1500 tourist
    /// citizens for any city. Above 100 it grows as 100 * log10, i.e. +200 for doubling
    /// attractiveness. Tourism can therefore never be more than a rounding error in a large city.
    ///
    /// This system does not disable or patch anything. It complements the native spawner by
    /// creating additional tourist households — using the same archetype, the same Household
    /// flags and the same outside-connection selection — whenever the city is below a target that
    /// scales with population. Everything downstream (HouseholdInitializeSystem, hotels,
    /// pathfinding, the economy) treats them exactly like native arrivals.
    ///
    /// Unlike the native spawner it resolves the outside connection FIRST and skips the arrival
    /// entirely if none is available, so it can never create the citizen-less zombie households
    /// described in Finding 3.
    /// </summary>
    public partial class TouristDemandSystem : GameSystemBase, Colossal.Serialization.Entities.IDefaultSerializable
    {
        private EntityQuery m_HouseholdPrefabQuery;
        private EntityQuery m_DemandParameterQuery;
        private EntityQuery m_AttractivenessParameterQuery;
        private EntityQuery m_TouristHouseholdQuery;

        /// <summary>The outside connections and what each can deliver; shared, see the class.</summary>
        private ArrivalConnectionCache m_Connections;

        /// <summary>
        /// The household templates, taken from m_HouseholdPrefabQuery once after a load rather
        /// than copied out of it on every spawn. Prefabs live for the whole session.
        /// </summary>
        private NativeArray<Entity> m_PrefabEntities;
        private NativeArray<ArchetypeData> m_PrefabArchetypes;
        private NativeArray<HouseholdData> m_PrefabHouseholds;
        private bool m_PrefabsCached;

        /// <summary>
        /// A safety ceiling on parties created in one update, not a pacing control. The pacing is
        /// deficit / (party size x kFillUpdates), which tops out near 340 parties at the largest
        /// MaximumTourists the settings allow. This exists only so that a broken figure upstream —
        /// a census gone wrong, a setting edited by hand — cannot create tens of thousands of
        /// entities in one frame.
        ///
        /// It replaces the MaxArrivalsPerUpdate cap, which was three times a slider whose minimum
        /// was 128, so never below 384, and therefore never bound.
        /// </summary>
        private const int kMaxArrivalsPerUpdate = 1024;

        private EntityQuery m_LeakedHouseholdQuery;
        /// <summary>
        /// Citizens per travel party, used to turn a shortfall in people into a number of
        /// households to create. Measured at roughly 2.3 across a session with the group-size
        /// preference at its default; the exact value only affects how briskly the gap closes.
        /// </summary>
        internal const float kAveragePartySize = 2.3f;

        /// <summary>
        /// Updates over which to close the shortfall. This system runs 1,024 times per in-game
        /// month, so 128 fills a gap over roughly an eighth of a month.
        ///
        /// Halved from 256, which doubles the arrival rate for any given shortfall: parties is
        /// deficit / (partySize x this), so the horizon is the rate's only divisor.
        ///
        /// Worth being deliberate about, because a faster spawner is only a gain if arrivals
        /// survive. While leisure was emptying wallets in under an in-game day, the extra arrivals
        /// were evicted as TouristNoMoney within a day of landing and the rate simply pinned at its
        /// ceiling — the same waste the comment in OnUpdate records from the old deficit / 16 form.
        /// This is halved alongside the leisure repricing, not instead of it.
        /// </summary>
        private const int kFillUpdates = 128;

        /// <summary>
        /// Headroom on the target, so the city settles at the figure rather than short of it.
        ///
        /// Arrivals are paced against the gap — <c>deficit / (partySize x kFillUpdates)</c> — and
        /// visitors leave on their own schedule while that gap is being closed, so aiming exactly
        /// at the target means arriving at it only asymptotically and sitting below it in practice.
        /// Aiming a little past it is what makes the settled population land on the number.
        ///
        /// It is applied inside ComputeTarget, after the bed ceiling and before the player's — and
        /// that ordering is the whole point. It used to be applied last, in OnUpdate, to a figure
        /// that had already been clamped to MaximumTourists, so the setting behaved as a ceiling
        /// forty per cent above its own label. Moving it one step earlier leaves every other number
        /// exactly where it was and makes the ceiling the last word, which is what a ceiling is.
        ///
        /// Deliberately still after the bed ceiling. In a city short of rooms the target is then
        /// above the beds, so arrivals keep every room taken rather than settling a little short of
        /// full, and a full city is what the game's hotel trigger needs to see (see ComputeTarget).
        /// </summary>
        private const float kTargetHeadroom = 1.4f;

        private EntityQuery m_HotelQuery;

        private ComponentLookup<DynamicHousehold> m_DynamicHouseholds;

        /// <summary>What the last census jobs counted; see <see cref="Census"/>.</summary>
        private NativeArray<int> m_Census;
        private JobHandle m_CensusJob;
        private bool m_CensusPending;

        /// <summary>Hotel rooms at the last census.</summary>
        private int m_HotelRooms;
        private EntityQuery m_ArrivedQuery;

        private CitySystem m_CitySystem;
        private SimulationSystem m_SimulationSystem;
        private TimeSystem m_TimeSystem;
        private ClimateSystem m_ClimateSystem;
        private EndFrameBarrier m_EndFrameBarrier;
        private TouristSpawnSystem m_NativeSpawnSystem;

        /// <summary>
        /// Realistic Trips disables TouristSpawnSystem and runs this copy of it instead. Found by
        /// name, so that the mod is not a dependency.
        /// </summary>
        private const string kRealisticTripsSpawner = "Time2Work.Systems.Time2WorkTouristSpawnSystem";

        /// <summary>The spawners this system turned off, and only those: what to turn back on.</summary>
        private readonly List<ComponentSystemBase> m_StoodDownSpawners = new List<ComponentSystemBase>();
        private HotelWelcomeSystem m_WelcomeSystem;

        private bool m_NativeSpawnerDisabled;

        /// <summary>Leaked empty households cleaned up since load.</summary>
        public int LeakedHouseholdsRemoved { get; private set; }

        /// <summary>Whether the native tourist spawner is currently stood down.</summary>
        public bool NativeSpawnerDisabled => m_NativeSpawnerDisabled;

        /// <summary>
        /// Tourist citizens staying in the city, from the most recent update.
        ///
        /// Excludes cruise passengers, who are ashore for the day and need no lodging. This is the
        /// figure the demand maths runs on, so folding them in would make a docked ship look like
        /// satisfied demand.
        /// </summary>
        public int CurrentTourists { get; private set; }

        /// <summary>
        /// Tourist citizens per occupied tourist household — the people who share one hotel room.
        /// Zero until the first count.
        /// </summary>
        public float AveragePartySize { get; private set; }

        /// <summary>
        /// Hotel rooms in the city and how many are taken, from this system's own count (at most
        /// 256 frames old). The game's figure, Tourism.m_Lodging, is refreshed by TourismSystem
        /// only every 32768 frames, three in-game hours, and read 75% in a city whose hotels were
        /// 95% full. Zero until the first count.
        /// </summary>
        public int RoomsTotal { get; private set; }

        public int RoomsOccupied { get; private set; }

        /// <summary>Target tourist citizen count from the most recent update.</summary>
        public int TargetTourists { get; private set; }

        /// <summary>
        /// Tourist demand from the city itself — population and attractiveness only, with no
        /// contribution from hotel rooms or opening boosts.
        ///
        /// This is what tells you whether more hotels are warranted. Using the full target would
        /// be circular: rooms raise the target, which would then justify more rooms indefinitely.
        /// </summary>
        public int IntrinsicTarget { get; private set; }

        /// <summary>Households this system tried to create since load.</summary>
        public int SpawnAttempts { get; private set; }

        /// <summary>
        /// Tourists dispatched through each connection type, as (road, train, air, ship).
        ///
        /// Counted in citizens rather than households, because a household is one to four people
        /// and the interesting question is how many visitors each mode delivers.
        ///
        /// This is a flow, not a population: it counts everyone who came through the door over a
        /// month, where CurrentTourists counts who is standing in the city right now. The two
        /// differ by the average length of stay and are not expected to be close.
        ///
        /// Counted on conversion, once a dispatched household has actually been given citizens.
        /// Anything the game discards before that is never counted, so this is visitors confirmed
        /// rather than arrivals sent.
        ///
        /// A trailing window, not a calendar bucket: this is everyone who came through the door
        /// over the last in-game month, ending now. See AdvanceArrivalWindow.
        /// </summary>
        public int4 MonthlyArrivalsByMode => m_WindowTotal;

        /// <summary>
        /// One slice of the trailing month, in frames. 262144 frames make an in-game day, which
        /// with the shipped m_DaysPerYear = 12 is one displayed month, so 128 slices of 2048
        /// frames tile the window exactly.
        ///
        /// The slice size is what the row's resolution costs: the figure steps once per slice
        /// rather than continuously. At 2048 frames that is 1/128th of an in-game day, a few
        /// seconds of real play — fine enough to read as sliding, coarse enough that the saved
        /// buffer is 128 entries rather than the 1024 a per-update slice would need.
        /// </summary>
        private const int kFramesPerBucket = 2048;

        /// <summary>Slices in the window. kFramesPerBucket * this == 262144.</summary>
        private const int kBucketCount = 262144 / kFramesPerBucket;

        /// <summary>
        /// Saves from 2.0.4 and earlier, which kept the window on an entity. Only read on load, to
        /// remove it. See <see cref="Components.TouristArrivalWindowData"/>.
        /// </summary>
        private EntityQuery m_LegacyArrivalWindowQuery;

        /// <summary>
        /// The trailing month, one slice per element in ring order, by connection type (road,
        /// train, air, ship). Summing the whole array gives the month.
        ///
        /// Saved with this system (IDefaultSerializable), not on an entity. Up to 2.0.4 it lived
        /// on a singleton entity, and neither half of that worked: the slices were
        /// IEmptySerializable, which saves that the buffer exists and nothing of what is in it, so
        /// every load came back with an empty buffer and the window started again from zero; and
        /// the cursor was an ISerializable component, written by the same managed-fallback job that
        /// crashed saves in TourismLedgerData. A system's serializer runs on the main thread, with
        /// no job involved.
        /// </summary>
        private NativeArray<int4> m_Buckets;

        /// <summary>
        /// Absolute slice index last written, i.e. frameIndex / kFramesPerBucket.
        ///
        /// Absolute rather than the ring position, because the gap between this and the current
        /// frame is what says how many slices the window has slid past and must therefore clear.
        /// Zero is a real slice index on a new city, so "nothing recorded yet" is -1.
        /// </summary>
        private long m_LastBucket = -1;

        /// <summary>Layout version of the saved window, written first.</summary>
        private const int kWindowSaveVersion = 1;

        /// <summary>Ring position being written this update, and the counts destined for it.</summary>
        private int m_CurrentBucket;
        private int4 m_BucketAccumulator;

        /// <summary>
        /// The window sum, kept as a field rather than recomputed on read.
        ///
        /// MonthlyArrivalsByMode is read by two UI systems at interface frequency, and walking 128
        /// buffer entries for each of them would be work done hundreds of times a second to
        /// produce a number that changes once every few seconds.
        /// </summary>
        private int4 m_WindowTotal;

        /// <summary>Arrivals so far in the current month, for diagnostics that need a live figure.</summary>
        public int4 ThisMonthArrivals => m_ThisMonthArrivals;

        /// <summary>Calendar month index, 0-11. Lets other systems reset on the same boundary.</summary>
        public int MonthIndex => m_CurrentMonth;

        private int4 m_ThisMonthArrivals;
        private int m_CurrentMonth = -1;

        /// <summary>Households actually created — attempts minus failed connection lookups.</summary>
        public int SpawnSuccesses { get; private set; }

        // 262144 frames per day; 256 gives 1024 updates/day, matching the cadence at which the
        // native spawner would realistically deliver arrivals without bursting.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 256;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_CitySystem = World.GetOrCreateSystemManaged<CitySystem>();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_ClimateSystem = World.GetOrCreateSystemManaged<ClimateSystem>();
            m_Connections = World.GetOrCreateSystemManaged<ArrivalConnectionCache>();

            // Households dispatched but not yet counted. They lose ArrivalMode once counted, so
            // this query drains itself.
            m_ArrivedQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<Components.ArrivalMode>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            m_NativeSpawnSystem = World.GetOrCreateSystemManaged<TouristSpawnSystem>();
            m_WelcomeSystem = World.GetOrCreateSystemManaged<HotelWelcomeSystem>();

            // Household prefabs to spawn from.
            //
            // DynamicHousehold is excluded deliberately, and this is NOT what the native tourist
            // spawner does — TouristSpawnSystem.cs:177 queries (ArchetypeData, HouseholdData) with
            // no exclusion, while the resident spawner at HouseholdSpawnSystem.cs:218 queries the
            // same two components plus Exclude<DynamicHousehold>().
            //
            // That difference matters, because HouseholdInitializeSystem skips dynamic prefabs
            // outright:
            //     if (m_DynamicHouseholds.HasComponent(prefab)) { continue; }        (:156)
            // and the `continue` bypasses the RemoveComponent<CurrentBuilding> at :250. So a
            // tourist household rolled onto a dynamic prefab is never given citizens, never stops
            // matching the initialise query, and is eventually culled as TouristNoTarget. It never
            // becomes a tourist.
            //
            // Roughly two thirds of household prefabs carry DynamicHousehold, so the native
            // tourist spawner loses about that share of everything it creates — on top of the
            // outside-connection losses in Finding 3.
            m_HouseholdPrefabQuery = GetEntityQuery(
                ComponentType.ReadOnly<ArchetypeData>(),
                ComponentType.ReadOnly<HouseholdData>(),
                ComponentType.Exclude<DynamicHousehold>());

            m_DemandParameterQuery = GetEntityQuery(ComponentType.ReadOnly<DemandParameterData>());

            // The weather terms TouristSpawnSystem applies to native arrivals.
            m_AttractivenessParameterQuery = GetEntityQuery(ComponentType.ReadOnly<AttractivenessParameterData>());

            // The trailing-month arrival window, saved with this system. The query only finds the
            // entity older saves kept it on, so it can be removed.
            m_Buckets = new NativeArray<int4>(kBucketCount, Allocator.Persistent);
            m_LegacyArrivalWindowQuery = GetEntityQuery(
                ComponentType.ReadOnly<Components.TouristArrivalWindowData>());

            // Counting query: only households that actually hold citizens count as tourists.
            //
            // Cruise passengers are excluded, and this is load-bearing rather than tidy. They are
            // TouristHouseholds with citizens, so counting them would shrink the deficit that
            // drives the ordinary spawner and throttle real arrivals — two thousand day trippers
            // would crowd out the visitors who actually stay. Worse, ComputeTarget caps the target
            // at hotelRooms, so passengers who occupy no room at all would be consuming a target
            // whose whole purpose is to size lodging demand.
            //
            // Who is ashore for the day is CruiseVoyageSystem's to count, not this system's.
            m_TouristHouseholdQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<HouseholdCitizen>(),
                ComponentType.Exclude<Components.CruisePassenger>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            // Households the native spawner rolled onto a DynamicHousehold prefab. These never get
            // citizens (HouseholdInitializeSystem.cs:156), and because they are never initialised
            // they never receive UpdateFrame either — so TouristHouseholdBehaviorSystem never adds
            // LodgingSeeker, TouristFindTargetSystem never sees them, and nothing ever deletes
            // them. They accumulate for the lifetime of the save.
            //
            // Identified precisely by still holding CurrentBuilding (the initialise pass removes
            // it at :250) while having no citizens.
            m_LeakedHouseholdQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<CurrentBuilding>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            // Hotels, for sizing demand against the rooms the city has actually built.
            m_HotelQuery = GetEntityQuery(
                ComponentType.ReadOnly<LodgingProvider>(),
                ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<Renter>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_DynamicHouseholds = GetComponentLookup<DynamicHousehold>(isReadOnly: true);
            m_Census = new NativeArray<int>(Census.Length, Allocator.Persistent);

            RequireForUpdate(m_HouseholdPrefabQuery);
            RequireForUpdate(m_DemandParameterQuery);
        }

        protected override void OnDestroy()
        {
            m_CensusJob.Complete();
            m_Census.Dispose();
            if (m_Buckets.IsCreated)
            {
                m_Buckets.Dispose();
            }

            DisposePrefabCache();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            // Scheduled 256 frames ago; this only collects its counts.
            m_CensusJob.Complete();

            TourismOverhaulSetting settings = Mod.Settings;
            if (settings == null)
            {
                return;
            }

            Entity city = m_CitySystem.City;
            if (city == Entity.Null || !EntityManager.HasComponent<Tourism>(city))
            {
                return;
            }

            int attractiveness = EntityManager.GetComponentData<Tourism>(city).m_Attractiveness;

            int population = 0;
            if (EntityManager.HasComponent<Population>(city))
            {
                population = EntityManager.GetComponentData<Population>(city).m_Population;
            }

            // Slide the window before anything is counted, so this update's arrivals land in the
            // slice they belong to rather than in whichever one was current last time.
            AdvanceArrivalWindow();

            bool counted = m_CensusPending;

            if (counted)
            {
                m_CensusPending = false;
                ApplyCensus(settings);
            }

            RollOverMonthIfNeeded();

            FlushArrivalWindow();

            ScheduleCensus(settings.FixTouristDemand && settings.ReplaceNativeSpawner);

            // Nothing is known about this world yet — right after a load, or the first update. A
            // zero head count would read as an empty city and spawn a full shortfall of arrivals.
            if (!counted)
            {
                return;
            }

            // Extra allowance from hotels inside their opening period. Added on top of the target
            // rather than folded into it, so these are genuinely additional visitors rather than
            // the same tourists moving to the new hotel.
            int welcomeBonus = m_WelcomeSystem != null ? m_WelcomeSystem.WelcomeBonus : 0;

            // Demand, then the opening allowance, then the player's ceiling — in that order.
            //
            // ComputeTarget already carries the headroom and the bed ceiling. The welcome bonus is
            // deliberately outside it, because an opening is extra visitors rather than a larger
            // steady state, and ApplyMaximum is deliberately outside both: MaximumTourists is an
            // upper bound on tourist citizens, so nothing may be added after it.
            TargetTourists = ApplyMaximum(
                ComputeTarget(
                    settings, attractiveness, population, m_HotelRooms, PeoplePerRoom(),
                    out int intrinsicTarget)
                + welcomeBonus,
                settings);

            IntrinsicTarget = intrinsicTarget;

            ReportCurrentTourists(settings, city);

            if (!settings.FixTouristDemand)
            {
                RestoreNativeSpawner();
                return;
            }

            // Our spawner covers demand, and the native one leaks a dead household for roughly
            // every two it creates, so let it stand down rather than compete.
            if (settings.ReplaceNativeSpawner)
            {
                DisableNativeSpawner();
            }
            else
            {
                RestoreNativeSpawner();
            }

            int deficit = TargetTourists - CurrentTourists;
            if (deficit <= 0)
            {
                return;
            }

            // Convert the shortfall into a number of travel parties, then spread it over a fill
            // horizon so the city approaches its target instead of overshooting.
            //
            // The old form was deficit / 16, which had a unit error: deficit counts citizens while
            // arrivals counts households, and a household is a party of two or three. It also took
            // no account of how often this runs — 1,024 times per in-game month — so a shortfall of
            // 20,000 asked for 1,250 parties per update, over a thousand times a month. The spawner
            // simply pinned at its ceiling and stayed there, dispatching a quarter of a million
            // visitors a month to sustain eighteen thousand. Measured: cutting the rate sixfold left
            // the tourist population unchanged, so the surplus was pure waste — entities created,
            // initialised, emptied and cleaned up, costing simulation time for no visitors.
            //
            // Dividing by the party size and the horizon makes the rate proportional to the gap, so
            // it settles by itself: wide gap, brisk arrivals; nearly full, a trickle. Numbers still
            // climb whenever the target exceeds the population, and the target already rises with
            // attractiveness, population and hotel rooms — so building rooms while attractiveness is
            // high reopens the gap and arrivals pick up again on their own.
            //
            // The pacing is the only limit that binds. The per-update cap this once had never did
            // (see kMaxArrivalsPerUpdate), so what is left is a safety ceiling.
            //
            // Weather scales the rate exactly as it scales the native spawner, whose chance of an
            // arrival is GetSpawnProbability x GetWeatherEffect (TourismSystem:201,
            // TouristSpawnSystem:85): between half and one and a half times, from temperature,
            // rain or snow and storms. Applied to the rate and not the target, as the native
            // spawner does, so bad weather slows arrivals without lowering the level they settle at.
            float rate = deficit / (kAveragePartySize * kFillUpdates) * WeatherEffect();
            int parties = (int)math.ceil(rate);
            int arrivals = math.clamp(parties, 1, kMaxArrivalsPerUpdate);

            SpawnTouristHouseholds(arrivals, settings);
        }

        private void DisableNativeSpawner()
        {
            if (m_NativeSpawnerDisabled || m_NativeSpawnSystem == null)
            {
                return;
            }

            foreach (ComponentSystemBase system in World.Systems)
            {
                if (system.Enabled
                    && (system == m_NativeSpawnSystem || system.GetType().FullName == kRealisticTripsSpawner))
                {
                    m_StoodDownSpawners.Add(system);
                }
            }

            foreach (ComponentSystemBase system in m_StoodDownSpawners)
            {
                system.Enabled = false;
            }

            m_NativeSpawnerDisabled = true;
            Mod.Log.Info("Native TouristSpawnSystem disabled; arrivals handled by TourismOverhaul.");
        }

        private void RestoreNativeSpawner()
        {
            if (!m_NativeSpawnerDisabled || m_NativeSpawnSystem == null)
            {
                return;
            }

            foreach (ComponentSystemBase system in m_StoodDownSpawners)
            {
                system.Enabled = true;
            }

            m_StoodDownSpawners.Clear();
            m_NativeSpawnerDisabled = false;
            Mod.Log.Info("Native TouristSpawnSystem restored.");
        }

        /// <summary>
        /// The weather's effect on arrivals, exactly as the native spawner takes it:
        /// TourismSystem.GetWeatherEffect with the same climate readings TouristSpawnSystem passes
        /// (:202-207), a factor between 0.5 and 1.5. One when the parameters are not loaded yet.
        /// </summary>
        private float WeatherEffect()
        {
            if (m_ClimateSystem == null || m_AttractivenessParameterQuery.IsEmptyIgnoreFilter)
            {
                return 1f;
            }

            return TourismSystem.GetWeatherEffect(
                m_AttractivenessParameterQuery.GetSingleton<AttractivenessParameterData>(),
                m_ClimateSystem.classification,
                m_ClimateSystem.temperature,
                m_ClimateSystem.precipitation,
                m_ClimateSystem.isRaining,
                m_ClimateSystem.isSnowing);
        }

        /// <summary>
        /// Writes the census head count into the city's Tourism.m_CurrentTourists, which the
        /// game's hotel trigger reads (CommercialDemandSystem:187).
        ///
        /// The native figure is CountHouseholdDataSystem's, which counts a tourist household only
        /// while it holds a Target (:481), so every visitor between destinations was missing from
        /// it; and TourismSystem refreshes it only every 32768 frames. This system's census counts
        /// every staying visitor, every 256 frames.
        ///
        /// Tourism.m_AverageTourists used to be overwritten too, with the target. Nothing in game
        /// 1.7 reads that field — the tourism panel reads the TouristCount statistic — so it is now
        /// left as TourismSystem computes it.
        /// </summary>
        private void ReportCurrentTourists(TourismOverhaulSetting settings, Entity city)
        {
            // TargetTourists is zero until this system has a census to work from.
            if (!settings.FixReporting || TargetTourists <= 0)
            {
                return;
            }

            Tourism tourism = EntityManager.GetComponentData<Tourism>(city);

            if (tourism.m_CurrentTourists == CurrentTourists)
            {
                return;
            }

            tourism.m_CurrentTourists = CurrentTourists;
            EntityManager.SetComponentData(city, tourism);
        }

        /// <summary>
        /// The player's ceiling, and the only place it is applied.
        ///
        /// A hard minimum against the setting, not <c>max(vanillaTarget, MaximumTourists)</c> as
        /// this used to be. That form meant a ceiling below what the base game would have produced
        /// could never bind — TourismSystem.GetTargetTourists reaches 1500 at attractiveness 100 and
        /// around 1800 beyond it, against a slider that starts at 1500 — so the bottom of the
        /// range did nothing. If the player asks for fewer visitors than vanilla would send, that
        /// is the answer they get.
        ///
        /// Zero or below disables the ceiling rather than emptying the city, which is what a
        /// player who drags a limit to nothing means by it.
        /// </summary>
        private static int ApplyMaximum(int target, TourismOverhaulSetting settings)
        {
            return settings.MaximumTourists > 0
                ? math.min(target, settings.MaximumTourists)
                : target;
        }

        /// <summary>
        /// The tourist target, and beside it the intrinsic target: demand from the city alone,
        /// population and attractiveness, with no rooms and no boosts, capped by the player's
        /// ceiling. The two share their first terms, so they are worked out together.
        ///
        /// Neither drops below what the base game would have produced, so this can only add
        /// tourists, never remove them.
        /// </summary>
        private static int ComputeTarget(
            TourismOverhaulSetting settings, int attractiveness, int population, int hotelRooms,
            float peoplePerRoom, out int intrinsicTarget)
        {
            int vanillaTarget = TourismSystem.GetTargetTourists(math.max(0, attractiveness));

            if (!settings.FixTouristDemand)
            {
                intrinsicTarget = vanillaTarget;
                return vanillaTarget;
            }

            // Attractiveness is capped near 100 by TourismSystem's logistic curve, but city
            // modifiers can push it higher; allow that to matter without letting it run away.
            float attractivenessFactor = math.clamp(attractiveness / 100f, 0f, 4f);

            float scaled = population / 1000f
                           * settings.TouristsPerThousandCitizens
                           * attractivenessFactor;

            intrinsicTarget = ApplyMaximum((int)math.round(math.max(vanillaTarget, scaled)), settings);

            // Rooms built are themselves a draw. A hotel earns per guest but pays a full payroll
            // regardless, so a new hotel opening into a city with no spare demand is insolvent from
            // day one. Letting the target rise with capacity means opening a hotel brings visitors
            // rather than merely dividing the existing ones — which is the difference between a
            // welcome boost and taking guests from the hotel down the road.
            //
            // Still gated by attractiveness, so rooms alone cannot conjure tourists into an
            // unattractive city.
            float roomDriven = hotelRooms
                               * (math.clamp(settings.HotelRoomDemandOccupancy, 0, 100) / 100f)
                               * attractivenessFactor;

            int target = (int)math.round(math.max(vanillaTarget, math.max(scaled, roomDriven)));

            // Never ask for more tourists than there are beds.
            //
            // A tourist who cannot book a room is evicted the same evening as TouristNoHotel, so
            // targeting beyond hotel capacity does not raise the tourist count — it just runs the
            // spawner flat out, burning pathfinding on arrivals that leave immediately. Capacity is
            // the real ceiling, so aim at it rather than past it.
            //
            // Beds are people, not rooms: a room takes a whole party (HotelReserveJob decrements
            // m_FreeRooms once per household). Capping a head count at the room count held the
            // city to about 1.4 / 2.3 = 61% occupancy, and that stopped hotels being built at all.
            // The game builds one only while tourists x m_HotelRoomPercentRequirement > rooms
            // (CommercialDemandSystem:187), and the requirement is rooms per party divided by party
            // size (TouristEconomySystem), so with the default 1.2 it needs occupancy above about
            // 83%. That is unreachable at 61%, so once a city had any hotel, the hotel and motel
            // zones never built again however high the tourist demand bar read.
            if (hotelRooms > 0)
            {
                target = math.min(target, (int)math.round(hotelRooms * peoplePerRoom));
            }
            else if (target == 0)
            {
                // With no hotel rooms yet, the first zoned motel or hotel can never become
                // viable if demand remains at zero. Force one visitor so the lodging demand
                // machinery can kick in and the first_zone_build_exception can work.
                target = 1;
            }

            // Headroom last, so the settled population lands on the figure rather than short of
            // it — see kTargetHeadroom for why it sits here and not before the bed ceiling. The
            // player's own ceiling is applied by the caller, after the opening allowance, and is
            // the only thing that comes after this.
            return (int)math.round(target * kTargetHeadroom);
        }

        /// <summary>
        /// Chooses which household template an arriving group uses.
        ///
        /// Each template has fixed occupant counts, and both the native tourist spawner and this
        /// one would otherwise pick uniformly at random — the game does not even use the m_Weight
        /// field the templates carry. Most templates are small, so arrivals average well under two
        /// people and tourist numbers grow slowly for the entity cost.
        ///
        /// Biasing the choice toward larger groups raises tourist head count without creating more
        /// households, which is cheaper: one four-person family costs a single household entity,
        /// one pathfinding request and one hotel room, where four solo travellers cost four of
        /// each.
        ///
        /// Uses tournament selection: sample a few templates and keep the largest. At a preference
        /// of 0 that samples one, which is the vanilla uniform pick.
        /// </summary>
        private static int SelectHouseholdPrefab(
            NativeArray<HouseholdData> householdDatas, ref Random random, TourismOverhaulSetting settings)
        {
            int count = householdDatas.Length;

            if (count == 0)
            {
                return 0;
            }

            int samples = 1 + (int)math.round(math.clamp(settings.PreferLargerTouristGroups, 0, 100) / 25f);

            int best = random.NextInt(count);
            int bestSize = CountOccupants(householdDatas[best]);

            for (int i = 1; i < samples; i++)
            {
                int candidate = random.NextInt(count);
                int size = CountOccupants(householdDatas[candidate]);

                if (size > bestSize)
                {
                    best = candidate;
                    bestSize = size;
                }
            }

            return best;
        }

        /// <summary>
        /// Banks the month's arrival counts when the in-game calendar turns over.
        ///
        /// Derived from normalizedDate, the position through the year, rather than from
        /// GetCurrentDateTime().Month. That property cannot be used: the date is built as
        ///
        ///     day = 1 + floor(daysPerYear * normalizedDate) % daysPerYear     (TimeSystem:183)
        ///     CreateDateTime(year, day, ...) => DateTime(0).AddDays(day - 1)  (TimeSystem:165)
        ///
        /// and TimeSettingsPrefab ships m_DaysPerYear = 12, so day never exceeds 12 and the
        /// resulting DateTime never leaves January. Month is permanently 1, so a rollover keyed on
        /// it never fires and the counters accumulate for the whole session.
        ///
        /// Twelve months to a year is a calendar fact rather than a game setting, so scaling
        /// normalizedDate by 12 gives the displayed month whatever daysPerYear is set to. With the
        /// shipped value of 12 that also means one in-game day is one displayed month.
        /// </summary>
        private void RollOverMonthIfNeeded()
        {
            if (m_TimeSystem == null)
            {
                return;
            }

            int month = (int)math.floor(math.saturate(m_TimeSystem.normalizedDate) * 12f) % 12;

            if (month == m_CurrentMonth)
            {
                return;
            }

            m_ThisMonthArrivals = default;
            m_CurrentMonth = month;
        }

        /// <summary>
        /// Slides the trailing month forward to the current frame.
        ///
        /// The window is a ring of per-slice counts. Sliding it means clearing every slice the
        /// window has moved past since the last update — those now sit more than a month in the
        /// past — and pointing the cursor at the slice the current frame falls in. Nothing else
        /// moves, which is what makes this a window rather than a counter: the oldest slice ages
        /// out at the same rate the newest fills, so the figure neither climbs all month nor drops
        /// to zero at a boundary.
        ///
        /// A calendar bucket was the wrong shape here, and so was the smoothed rate that replaced
        /// it. With m_DaysPerYear = 12 a displayed month is one in-game day, over an hour of real
        /// play, so a total climbed for that whole hour before it meant anything; and both forms
        /// lived in system fields that nothing saved, so both reset on reload. The window is saved,
        /// by this system's Serialize.
        ///
        /// Bucket indices are absolute (frameIndex / kFramesPerBucket) rather than ring positions,
        /// because the distance between two of them is what says how much to clear. Comparing ring
        /// positions cannot distinguish "one slice on" from "one slice short of a full lap".
        /// </summary>
        private void AdvanceArrivalWindow()
        {
            if (m_SimulationSystem == null)
            {
                return;
            }

            long bucket = m_SimulationSystem.frameIndex / kFramesPerBucket;

            m_CurrentBucket = (int)(bucket % kBucketCount);

            if (m_LastBucket == bucket)
            {
                return;
            }

            // How far the window has slid. A lap or more means every slice now predates the
            // window, so they all go; -1 (never written) takes the same path, because starting
            // from an unknown cursor is exactly the case where nothing in the ring can be trusted.
            //
            // Treating -1 as a distance of zero instead would walk from bucket 0 to the current
            // one, which on a mature save is millions of iterations to clear 128 slices.
            long elapsed = m_LastBucket < 0
                ? kBucketCount
                : bucket - m_LastBucket;

            if (elapsed < 0 || elapsed >= kBucketCount)
            {
                ClearWindow();
            }
            else
            {
                // Clear only what the window has slid past, oldest first.
                for (long i = m_LastBucket + 1; i <= bucket; i++)
                {
                    m_Buckets[(int)(i % kBucketCount)] = default;
                }
            }

            m_LastBucket = bucket;
        }

        /// <summary>
        /// Writes this update's arrivals into the current slice and re-totals the window.
        ///
        /// Accumulated during the update and written once, rather than written per arrival,
        /// because CountConvertedArrivals can attribute several hundred in a single pass.
        /// </summary>
        private void FlushArrivalWindow()
        {
            if (math.any(m_BucketAccumulator != 0))
            {
                m_Buckets[m_CurrentBucket] += m_BucketAccumulator;
                m_BucketAccumulator = default;
            }

            m_WindowTotal = SumWindow();
        }

        private int4 SumWindow()
        {
            int4 total = default;

            for (int i = 0; i < m_Buckets.Length; i++)
            {
                total += m_Buckets[i];
            }

            return total;
        }

        private void ClearWindow()
        {
            for (int i = 0; i < m_Buckets.Length; i++)
            {
                m_Buckets[i] = default;
            }
        }

        public void SetDefaults(Colossal.Serialization.Entities.Context context)
        {
            // A save from before the window was kept here, or a new city: start empty. -1, not 0,
            // because 0 is a real slice index — a new city starts at frame 0 — and the two mean
            // opposite things when the window is first slid.
            ClearWindow();
            m_LastBucket = -1;
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : Colossal.Serialization.Entities.IWriter
        {
            writer.Write(kWindowSaveVersion);
            writer.Write(m_LastBucket);
            writer.Write(m_Buckets.Length);

            for (int i = 0; i < m_Buckets.Length; i++)
            {
                writer.Write(m_Buckets[i]);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : Colossal.Serialization.Entities.IReader
        {
            reader.Read(out int _);
            reader.Read(out m_LastBucket);
            reader.Read(out int count);

            // Every saved slice is read, whatever the count, so the reader ends where the block
            // does. A save written with a different slice count cannot be reinterpreted, so its
            // slices are discarded and the window starts again rather than being read as
            // something it is not.
            bool fits = count == kBucketCount;
            for (int i = 0; i < count; i++)
            {
                reader.Read(out int4 slice);
                if (fits)
                {
                    m_Buckets[i] = slice;
                }
            }

            if (!fits)
            {
                ClearWindow();
                m_LastBucket = -1;
            }
        }

        protected override void OnGameLoadingComplete(
            Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Counts taken in the previous world mean nothing in this one.
            m_CensusJob.Complete();
            m_CensusPending = false;

            // Taken again on first use, from whatever prefabs this load has.
            DisposePrefabCache();

            // A new city starts its window from nothing, whatever the map file carried.
            if (purpose == Colossal.Serialization.Entities.Purpose.NewGame)
            {
                ClearWindow();
                m_LastBucket = -1;
            }

            // Saves from 2.0.4 and earlier hold the window on an entity. Its slices were never
            // actually saved (see m_Buckets), so there is nothing to carry over; it is removed so
            // its cursor component is never written again.
            if (!m_LegacyArrivalWindowQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.DestroyEntity(m_LegacyArrivalWindowQuery);
                Mod.Log.Info("Arrivals window moved off its saved entity; it is now saved with its system.");
            }

            // The window is saved, but the total derived from it is not. Re-derive it here so the
            // row shows the restored figure on the first frame rather than a zero that lasts until
            // the next update.
            m_BucketAccumulator = default;
            m_WindowTotal = SumWindow();
        }

        /// <summary>
        /// Connection type to panel row index. The most specific mode wins, so a combined road and
        /// rail terminal counts as rail.
        /// </summary>
        private static byte ModeIndex(OutsideConnectionTransferType type)
        {
            if ((type & OutsideConnectionTransferType.Air) != 0) return 2;
            if ((type & OutsideConnectionTransferType.Ship) != 0) return 3;
            if ((type & OutsideConnectionTransferType.Train) != 0) return 1;
            return 0;
        }

        /// <summary>
        /// Rolls a mode against the split, exactly as BuildingUtils.GetRandomOutsideConnectionByParameters
        /// does: (road, train, air, ship) as cumulative thresholds, and None past their sum.
        /// </summary>
        private static OutsideConnectionTransferType RollArrivalType(ref Random random, float4 split)
        {
            float roll = random.NextFloat(1f);

            if (roll < split.x) return OutsideConnectionTransferType.Road;
            if (roll < split.x + split.y) return OutsideConnectionTransferType.Train;
            if (roll < split.x + split.y + split.z) return OutsideConnectionTransferType.Air;
            if (roll < split.x + split.y + split.z + split.w) return OutsideConnectionTransferType.Ship;

            return OutsideConnectionTransferType.None;
        }

        /// <summary>A connection that can deliver this mode, chosen evenly among those that can.</summary>
        private static bool TryPickConnection(
            NativeList<Entity> connections,
            NativeList<OutsideConnectionTransferType> usableTypes,
            OutsideConnectionTransferType mode,
            ref Random random,
            out Entity connection)
        {
            connection = Entity.Null;

            if (mode == OutsideConnectionTransferType.None)
            {
                return false;
            }

            int candidates = 0;

            for (int i = 0; i < usableTypes.Length; i++)
            {
                if ((usableTypes[i] & mode) != 0)
                {
                    candidates++;
                }
            }

            if (candidates == 0)
            {
                return false;
            }

            int pick = random.NextInt(candidates);

            for (int i = 0; i < usableTypes.Length; i++)
            {
                if ((usableTypes[i] & mode) != 0 && pick-- == 0)
                {
                    connection = connections[i];
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// How many people a household template will actually produce, on average.
        ///
        /// Not the same as CountOccupants, which sums the template's fields and is fine for
        /// comparing one template against another. HouseholdInitializeSystem does not spawn the
        /// child count — it spawns a random number below it (:173):
        ///
        ///     int num2 = random.NextInt(householdData.m_ChildCount);
        ///     for (int l = 0; l &lt; num2; l++) SpawnCitizen(...);
        ///
        /// while students, adults and elders are spawned exactly. Counting arrivals with the full
        /// child figure therefore over-reports every group, which is a large part of why arrivals
        /// looked so far out of step with the tourist population.
        /// </summary>
        private static int ExpectedOccupants(HouseholdData data)
        {
            int expectedChildren = math.max(0, data.m_ChildCount - 1) / 2;

            return data.m_StudentCount + data.m_AdultCount + data.m_ElderCount + expectedChildren;
        }

        private static int CountOccupants(HouseholdData data)
        {
            return data.m_ChildCount + data.m_AdultCount + data.m_ElderCount + data.m_StudentCount;
        }

        /// <summary>Takes up what the last census counted.</summary>
        private void ApplyCensus(TourismOverhaulSetting settings)
        {
            CurrentTourists = m_Census[Census.TouristCitizens];
            int parties = m_Census[Census.TouristParties];
            AveragePartySize = parties > 0 ? (float)CurrentTourists / parties : 0f;

            // Rooms only drive the target while the setting says they do; at 0 the bed ceiling is
            // off as well, as it always has been.
            m_HotelRooms = settings.HotelRoomDemandOccupancy > 0 ? m_Census[Census.HotelRooms] : 0;
            RoomsTotal = m_Census[Census.HotelRooms];
            RoomsOccupied = m_Census[Census.HotelRoomsOccupied];

            int4 arrivals = new int4(
                m_Census[Census.Arrivals],
                m_Census[Census.Arrivals + 1],
                m_Census[Census.Arrivals + 2],
                m_Census[Census.Arrivals + 3]);
            m_ThisMonthArrivals += arrivals;
            m_BucketAccumulator += arrivals;

            LeakedHouseholdsRemoved += m_Census[Census.LeakedRemoved];
        }

        /// <summary>Indices into m_Census, filled by the census jobs for the next update.</summary>
        private static class Census
        {
            public const int TouristCitizens = 0;
            public const int TouristParties = 1;
            public const int HotelRooms = 2;

            /// <summary>Four slots, road / rail / air / sea, in RecordArrival's order.</summary>
            public const int Arrivals = 3;
            public const int LeakedRemoved = 7;
            public const int HotelRoomsOccupied = 8;
            public const int Length = 9;
        }

        /// <summary>
        /// Schedules the counting this system used to do on the main thread, where reading
        /// HouseholdCitizen, Renter, LodgingProvider and the arrival tags waited for every job that
        /// writes them: 19 ms per update, up to 58 ms. The jobs run after those writers in the same
        /// frame and the next update reads what they found, 256 frames on. Head counts and room
        /// counts that old are well inside the fill horizon the spawner paces against.
        /// </summary>
        private void ScheduleCensus(bool cleanUpLeaks)
        {
            for (int i = 0; i < m_Census.Length; i++)
            {
                m_Census[i] = 0;
            }

            BufferTypeHandle<HouseholdCitizen> citizenType = GetBufferTypeHandle<HouseholdCitizen>(isReadOnly: true);

            JobHandle job = new CitizenCountJob
            {
                m_CitizenType = citizenType,
                m_Census = m_Census,
            }.Schedule(m_TouristHouseholdQuery, Dependency);

            job = new RoomCountJob
            {
                m_ProviderType = GetComponentTypeHandle<LodgingProvider>(isReadOnly: true),
                m_RenterType = GetBufferTypeHandle<Renter>(isReadOnly: true),
                m_Census = m_Census,
            }.Schedule(m_HotelQuery, job);

            if (!m_ArrivedQuery.IsEmptyIgnoreFilter)
            {
                job = new ArrivalJob
                {
                    m_EntityType = GetEntityTypeHandle(),
                    m_ModeType = GetComponentTypeHandle<Components.ArrivalMode>(isReadOnly: true),
                    m_CitizenType = citizenType,
                    m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
                    m_Census = m_Census,
                }.Schedule(m_ArrivedQuery, job);
            }

            if (cleanUpLeaks && !m_LeakedHouseholdQuery.IsEmptyIgnoreFilter)
            {
                m_DynamicHouseholds.Update(this);

                job = new LeakJob
                {
                    m_EntityType = GetEntityTypeHandle(),
                    m_PrefabType = GetComponentTypeHandle<PrefabRef>(isReadOnly: true),
                    m_CitizenType = citizenType,
                    m_DynamicHouseholds = m_DynamicHouseholds,
                    m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
                    m_Census = m_Census,
                }.Schedule(m_LeakedHouseholdQuery, job);
            }

            m_EndFrameBarrier.AddJobHandleForProducer(job);
            m_CensusJob = job;
            m_CensusPending = true;
            Dependency = job;
        }

        /// <summary>Tourist citizens staying in the city, and how many households hold any.</summary>
        [BurstCompile]
        private struct CitizenCountJob : IJobChunk
        {
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            public NativeArray<int> m_Census;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                BufferAccessor<HouseholdCitizen> citizens = chunk.GetBufferAccessor(ref m_CitizenType);

                for (int j = 0; j < chunk.Count; j++)
                {
                    int count = citizens[j].Length;
                    m_Census[Census.TouristCitizens] += count;

                    if (count > 0)
                    {
                        m_Census[Census.TouristParties]++;
                    }
                }
            }
        }

        /// <summary>
        /// Hotel rooms, free and taken, across every lodging company with a property. Not the
        /// harbour's stand-in provider, which has no PropertyRenter.
        /// </summary>
        [BurstCompile]
        private struct RoomCountJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<LodgingProvider> m_ProviderType;
            [ReadOnly] public BufferTypeHandle<Renter> m_RenterType;
            public NativeArray<int> m_Census;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<LodgingProvider> providers = chunk.GetNativeArray(ref m_ProviderType);
                BufferAccessor<Renter> renters = chunk.GetBufferAccessor(ref m_RenterType);

                for (int i = 0; i < chunk.Count; i++)
                {
                    m_Census[Census.HotelRooms] += math.max(0, providers[i].m_FreeRooms) + renters[i].Length;
                    m_Census[Census.HotelRoomsOccupied] += renters[i].Length;
                }
            }
        }

        /// <summary>
        /// Counts households that have now been given citizens, then forgets their arrival mode.
        ///
        /// This is what makes the arrivals figure mean "visitors who arrived" rather than "attempts
        /// that were made". A household that is dispatched and then discarded before initialisation
        /// never reaches this, so it is never counted — which is the whole point, since that was the
        /// bulk of the old figure.
        ///
        /// Counted in citizens actually present, not the template's expected head count, so the
        /// number matches the people standing in the city.
        /// </summary>
        [BurstCompile]
        private struct ArrivalJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<Components.ArrivalMode> m_ModeType;
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            public EntityCommandBuffer m_CommandBuffer;
            public NativeArray<int> m_Census;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (!chunk.Has(ref m_CitizenType))
                {
                    return;
                }

                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<Components.ArrivalMode> modes = chunk.GetNativeArray(ref m_ModeType);
                BufferAccessor<HouseholdCitizen> citizens = chunk.GetBufferAccessor(ref m_CitizenType);

                for (int i = 0; i < entities.Length; i++)
                {
                    int occupants = citizens[i].Length;

                    // Not initialised yet; leave the mode on it and try again next update.
                    if (occupants == 0)
                    {
                        continue;
                    }

                    // RecordArrival's mapping: 1 rail, 2 air, 3 sea, anything else road.
                    byte mode = modes[i].m_Mode;
                    int slot = mode >= 1 && mode <= 3 ? mode : 0;
                    m_Census[Census.Arrivals + slot] += occupants;

                    m_CommandBuffer.RemoveComponent<Components.ArrivalMode>(entities[i]);
                }
            }
        }

        /// <summary>
        /// Deletes tourist households that can never be initialised, in small batches so a save
        /// with a large accumulated backlog is cleared gradually rather than in one spike.
        ///
        /// Only households whose prefab carries DynamicHousehold are touched. Ours never do, and a
        /// normal household loses CurrentBuilding as soon as it is initialised, so a freshly
        /// spawned household waiting its turn is never mistaken for a leaked one — it would have to
        /// be both uninitialised and on a dynamic prefab, which is exactly the leak.
        /// </summary>
        [BurstCompile]
        private struct LeakJob : IJobChunk
        {
            private const int kMaxRemovalsPerUpdate = 64;

            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            [ReadOnly] public ComponentLookup<DynamicHousehold> m_DynamicHouseholds;
            public EntityCommandBuffer m_CommandBuffer;
            public NativeArray<int> m_Census;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);

                bool hasCitizens = chunk.Has(ref m_CitizenType);
                BufferAccessor<HouseholdCitizen> citizens = hasCitizens ? chunk.GetBufferAccessor(ref m_CitizenType) : default;

                for (int i = 0; i < chunk.Count && m_Census[Census.LeakedRemoved] < kMaxRemovalsPerUpdate; i++)
                {
                    if (hasCitizens && citizens[i].Length > 0)
                    {
                        continue;
                    }

                    if (!m_DynamicHouseholds.HasComponent(prefabs[i].m_Prefab))
                    {
                        continue;
                    }

                    m_CommandBuffer.AddComponent<Deleted>(entities[i]);
                    m_Census[Census.LeakedRemoved]++;
                }
            }
        }

        /// <summary>
        /// People a hotel room sleeps: the measured tourist party size, or the usual 2.3 before any
        /// tourists are counted. Rounded and clamped the way TouristEconomySystem rounds it for the
        /// room requirement, so the bed ceiling and the hotel trigger agree on what a room holds.
        /// </summary>
        private float PeoplePerRoom()
        {
            float partySize = AveragePartySize;

            return partySize >= 1f
                ? math.clamp(math.round(partySize * 10f) / 10f, 1f, 4f)
                : kAveragePartySize;
        }

        /// <summary>
        /// Creates one tourist household standing at a given location.
        ///
        /// The single copy of the creation sequence, called by the ordinary spawner above and by
        /// the cruise line through <see cref="CreateTouristHouseholdsAt"/>. Kept in one place
        /// deliberately: the archetype, the Tourist flag, the null hotel and the deferred
        /// ArrivalMode all have to agree, and two drifting copies of that is the kind of difference
        /// that produces households which look right and are never given citizens.
        /// </summary>
        private static Entity CreateTouristHousehold(
            EntityCommandBuffer commandBuffer,
            EntityArchetype archetype,
            Entity prefab,
            Entity location,
            byte arrivalMode)
        {
            Entity household = commandBuffer.CreateEntity(archetype);

            commandBuffer.SetComponent(household, new PrefabRef { m_Prefab = prefab });
            commandBuffer.SetComponent(household, new Household { m_Flags = HouseholdFlags.Tourist });
            commandBuffer.AddComponent(household, new TouristHousehold
            {
                m_Hotel = Entity.Null,
                m_LeavingTime = 0u
            });
            commandBuffer.AddComponent(household, new CurrentBuilding
            {
                m_CurrentBuilding = location
            });
            commandBuffer.AddComponent(household, new Components.ArrivalMode
            {
                m_Mode = arrivalMode
            });

            return household;
        }

        /// <summary>
        /// Creates tourist households standing at a building, and reports the entities so the
        /// caller can tag them further in the same command buffer.
        ///
        /// Used by the cruise line to put a ship's shore party ashore at its terminal. Unlike the
        /// ordinary spawner this resolves no outside connection, because a cruise passenger did not
        /// come through one — they came off a ship that is already in the city, and their arrival
        /// point is a real building on the road network rather than a point at the map edge. That
        /// difference matters more than it looks: the map-edge case is exactly the one the
        /// zero-radius pathfind origin strands, and this side-steps it entirely.
        ///
        /// Takes a target in **people** and creates however many parties it takes to reach it,
        /// which is the only way to land a predictable head count. Converting people to parties
        /// with an average party size does not work: the average is not a constant. It depends on
        /// which templates the group-size preference happens to favour, and every template
        /// overstates itself, because HouseholdInitializeSystem:173 spawns
        /// <c>random.NextInt(m_ChildCount)</c> children rather than the authored number. Dividing
        /// by a nominal 2.3 therefore delivers materially fewer people than it promises. Summing
        /// <see cref="ExpectedOccupants"/> as parties are created uses the same correction the
        /// arrival counters already apply.
        ///
        /// Returns the number of parties created, and reports the head count they are expected to
        /// produce. Entities pushed into <paramref name="created"/> are command buffer placeholders
        /// and cannot be read this frame, but can be added to.
        /// </summary>
        public int CreateTouristHouseholdsAt(
            Entity location,
            int people,
            byte arrivalMode,
            EntityCommandBuffer commandBuffer,
            NativeList<Entity> created,
            out int expectedPeople)
        {
            expectedPeople = 0;

            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null || people <= 0 || location == Entity.Null)
            {
                return 0;
            }

            if (!TryGetPrefabs(
                    out NativeArray<Entity> prefabEntities,
                    out NativeArray<ArchetypeData> archetypes,
                    out NativeArray<HouseholdData> householdDatas))
            {
                return 0;
            }

            Random random = new Random(
                math.max(1u, m_SimulationSystem.frameIndex * 2654435761u + 1013904223u));

            int parties = 0;

            // One party per person is the worst case, so this can never spin: every iteration
            // adds at least one expected occupant unless the template produces nobody, and the
            // bound catches that too.
            while (expectedPeople < people && parties < people)
            {
                int index = SelectHouseholdPrefab(householdDatas, ref random, settings);

                Entity household = CreateTouristHousehold(
                    commandBuffer, archetypes[index].m_Archetype, prefabEntities[index],
                    location, arrivalMode);

                created.Add(household);
                parties++;

                // A template that expects nobody would otherwise never close the gap. Count it
                // as one so the loop advances and the shortfall shows up in the reported total
                // rather than as a hang.
                expectedPeople += math.max(1, ExpectedOccupants(householdDatas[index]));
            }

            return parties;
        }

        /// <summary>
        /// The household templates, copied out of m_HouseholdPrefabQuery the first time they are
        /// needed after a load and kept. They used to be copied on every spawn and every cruise
        /// landing. False while the prefabs are not loaded, in which case nothing is kept and the
        /// next call tries again.
        /// </summary>
        private bool TryGetPrefabs(
            out NativeArray<Entity> prefabEntities,
            out NativeArray<ArchetypeData> archetypes,
            out NativeArray<HouseholdData> householdDatas)
        {
            if (!m_PrefabsCached)
            {
                DisposePrefabCache();

                m_PrefabEntities = m_HouseholdPrefabQuery.ToEntityArray(Allocator.Persistent);
                m_PrefabArchetypes = m_HouseholdPrefabQuery.ToComponentDataArray<ArchetypeData>(Allocator.Persistent);
                m_PrefabHouseholds = m_HouseholdPrefabQuery.ToComponentDataArray<HouseholdData>(Allocator.Persistent);
                m_PrefabsCached = m_PrefabEntities.Length > 0;
            }

            prefabEntities = m_PrefabEntities;
            archetypes = m_PrefabArchetypes;
            householdDatas = m_PrefabHouseholds;
            return m_PrefabsCached;
        }

        private void DisposePrefabCache()
        {
            if (m_PrefabEntities.IsCreated)
            {
                m_PrefabEntities.Dispose();
            }

            if (m_PrefabArchetypes.IsCreated)
            {
                m_PrefabArchetypes.Dispose();
            }

            if (m_PrefabHouseholds.IsCreated)
            {
                m_PrefabHouseholds.Dispose();
            }

            m_PrefabsCached = false;
        }

        /// <summary>
        /// Mirrors TouristSpawnSystem's creation sequence, with the outside connection resolved
        /// before the entity is created so a failed lookup costs nothing.
        /// </summary>
        private void SpawnTouristHouseholds(int count, TourismOverhaulSetting settings)
        {
            if (!TryGetPrefabs(
                    out NativeArray<Entity> prefabEntities,
                    out NativeArray<ArchetypeData> archetypes,
                    out NativeArray<HouseholdData> householdDatas))
            {
                return;
            }

            NativeArray<ArrivalConnectionCache.Entry> connectionArray = m_Connections.GetEntries();
            NativeList<Entity> connections = new NativeList<Entity>(connectionArray.Length, Allocator.Temp);
            NativeList<OutsideConnectionTransferType> usableTypes =
                new NativeList<OutsideConnectionTransferType>(connectionArray.Length, Allocator.Temp);

            try
            {
                if (connectionArray.Length == 0)
                {
                    return;
                }

                // Never at a connection the cruise line calls at: its stop there is held free for
                // the cruise complement, and an ordinary visitor spawned beside it would queue for
                // the ship too. See CruiseVoyageSystem.ServesCruiseLine.
                //
                // And only by a way in the connection actually has. The game's own pick
                // (BuildingUtils.GetRandomOutsideConnectionByParameters) matches the prefab's
                // declared types, so an air roll landed on any air marker whether or not a line
                // flies there — and a visitor set down at an unserved one can never get into the
                // city. TouristRoutingSystem already leaves those types out of the split; this
                // keeps a served connection of a type from sharing its rolls with unserved ones.
                for (int i = 0; i < connectionArray.Length; i++)
                {
                    ArrivalConnectionCache.Entry entry = connectionArray[i];

                    if (entry.m_ServesCruiseLine)
                    {
                        continue;
                    }

                    if (entry.m_Usable != OutsideConnectionTransferType.None)
                    {
                        connections.Add(entry.m_Connection);
                        usableTypes.Add(entry.m_Usable);
                    }
                }

                if (connections.Length == 0)
                {
                    return;
                }

                DemandParameterData demandParameters = m_DemandParameterQuery.GetSingleton<DemandParameterData>();

                Random random = new Random(math.max(1u, m_SimulationSystem.frameIndex * 747796405u + 2891336453u));

                EntityCommandBuffer commandBuffer = m_EndFrameBarrier.CreateCommandBuffer();

                for (int n = 0; n < count; n++)
                {
                    SpawnAttempts++;

                    // Resolve the arrival point first. If the roll lands on a transfer type the
                    // city has no usable way in for, skip rather than creating a household that
                    // can never arrive.
                    OutsideConnectionTransferType arrivalType =
                        RollArrivalType(ref random, demandParameters.m_TouristOCSpawnParameters);

                    if (!TryPickConnection(connections, usableTypes, arrivalType, ref random, out Entity connection))
                    {
                        continue;
                    }

                    SpawnSuccesses++;

                    int index = SelectHouseholdPrefab(householdDatas, ref random, settings);

                    // Attributed to the mode that was rolled and is served, which is also what the
                    // visitor actually travels by — a connection declaring road and rail is not
                    // "an air arrival" because of the order its flags are tested in.

                    // Arrivals stand at the outside connection, as the base game intends. Placing
                    // them at a terminal instead was tried and reverted: it did not reduce
                    // TouristNoTarget evictions, because the origin search uses a zero radius and
                    // so fails wherever the household is unless it lands exactly on a lane. It also
                    // meant no inbound plane or ship was ever generated — departures used the
                    // airport while arrivals appeared out of thin air — and the churn it left
                    // behind cost simulation performance.

                    // Counted later, when the household is actually given citizens. See ArrivalMode.
                    CreateTouristHousehold(
                        commandBuffer,
                        archetypes[index].m_Archetype,
                        prefabEntities[index],
                        connection,
                        ModeIndex(arrivalType));
                }
            }
            finally
            {
                usableTypes.Dispose();
                connections.Dispose();
            }
        }
    }
}
