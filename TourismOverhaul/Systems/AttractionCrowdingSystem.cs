using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Makes a crowded attraction less appealing, so tourists spread out instead of piling into the
    /// same few places, and holds historic buildings at their attractiveness bonus.
    ///
    /// WHY IT MATTERS
    ///
    /// A tourist rolls LeisureType.Attractions 30% of the time before anything else
    /// (LeisureSystem.SelectLeisureType:524-527). That trip goes through meetings to
    /// Purpose.VisitAttractions and SetupAttractionJob, whose candidates are every Building with an
    /// AttractivenessProvider (CitizenPathfindSetup:853), parks included, scored at
    /// -100 x attractiveness x random. Game 1.7 gave the leisure search a capacity penalty and a
    /// hard cap, but this search still has neither, and nothing in it notices how full a place is.
    ///
    /// ONE CAPACITY MODEL
    ///
    /// Every 1,024 frames a Burst job rebuilds each attraction's factor from the game's own
    /// count and capacity, the same figures the leisure search and the "Too crowded" icon use:
    ///
    ///     occupancy = visitors / capacity                       (LeisureUtils.TryGetProviderVisitors)
    ///     factor    = LeisureUtils.GetOccupancyValue(occupancy)  (the curve that scores a visit)
    ///     factor    = floor, at or past the hard cap             (m_CapacityHardCapMultiplier)
    ///
    /// The count includes the sightseers VisitorRegistrationSystem lists, and the capacity is the
    /// one VisitorCapacitySystem scales. A commercial building's capacity is its leisure renter's.
    ///
    /// An attraction with no visit location (most landmarks carry only an Attraction component)
    /// has no native count or capacity. For those the lot-area formula of earlier versions stays
    /// as a fallback, over the sightseers VisitorRegistrationSystem tallies standing there:
    ///
    ///     factor = 1 / (1 + visitors / (lot cells x kVisitorsPerLotCell x kCrowdTolerance))
    ///
    /// Up to 2.2.1 the counts came from ParkVisitorSpreadSystem's creature walk and a full park was
    /// "closed" at a lot-area limit; both were a second and third capacity model for the same thing.
    ///
    /// HOW IT IS APPLIED
    ///
    /// The game recomputes m_Attractiveness (AttractionSystem:88-130) every 256 frames: interval
    /// 16 over 16 update groups. A value written once is overwritten within 256 frames. So every
    /// frame, ordered after AttractionSystem, a Burst job adjusts the values the game has just
    /// rewritten. The query's change filter limits it to those chunks, and a value is only touched
    /// if it differs from the one this system last wrote there, so a chunk flagged changed without
    /// a real rewrite is never damped twice. Because the game supplies a fresh base every 256
    /// frames there is no base to capture, nothing ratchets, and switching either feature off
    /// restores every value within 256 frames with no cleanup.
    ///
    /// The same pass raises a historic building to the HistoricBuildingAttractiveness setting
    /// first, max(native, historic), then damps it like any other attraction. A zoned house has no
    /// AttractionData, so AttractionSystem rewrites it to about 0 every cycle; a bonus applied
    /// anywhere but here was in effect for a fraction of the time. HistoricAttractivenessSystem
    /// only gives historic buildings the component.
    ///
    /// Damped values also feed the city's total attractiveness, so a city whose attractions are
    /// packed reads as slightly less attractive. That was always the intent.
    /// </summary>
    public partial class AttractionCrowdingSystem : GameSystemBase
    {
        /// <summary>
        /// Fallback only. Visitors a single lot cell can absorb before the place feels busy. A 2x2
        /// square holds 4x this, a 10x10 attraction 25x as many.
        /// </summary>
        private const int kVisitorsPerLotCell = 4;

        /// <summary>
        /// Fallback only. The multiplier the retired AttractionCrowdTolerance setting applied to
        /// the lot-area capacity, fixed at that setting's default.
        /// </summary>
        private const int kCrowdTolerance = 2;

        /// <summary>Floor, and the value at the hard cap: still beats an ordinary building.</summary>
        private const float kMinimumFactor = 0.1f;

        /// <summary>The leisure search's hard cap, used if its parameters are missing (prefab default).</summary>
        private const float kDefaultHardCap = 2f;

        /// <summary>Frames between factor rebuilds.</summary>
        private const int kRebuildFrames = 1024;

        /// <summary>Upper bound of the historic setting's slider.</summary>
        private const int kMaxHistoricValue = 25;

        /// <summary>Change-filtered: only chunks the game has rewritten since the last run.</summary>
        private EntityQuery m_AttractionQuery;

        /// <summary>Unfiltered: every attraction, for the factor rebuild.</summary>
        private EntityQuery m_AllAttractionsQuery;

        private EntityQuery m_LeisureConfigQuery;
        private EntityQuery m_PathfindParametersQuery;
        private EntityQuery m_EconomyParametersQuery;

        private VisitorRegistrationSystem m_Registration;

        /// <summary>Attractions currently damped, and their factor. Absent means untouched.</summary>
        private NativeHashMap<Entity, float> m_Factors;

        /// <summary>The value this system last wrote to each attraction, so it never damps twice.</summary>
        private NativeHashMap<Entity, int> m_Written;

        /// <summary>
        /// From the last rebuild, read at the next: [0] attractions, [1] damped, [2] at the hard
        /// cap, [3] the strongest factor in thousandths.
        /// </summary>
        private NativeArray<int> m_Stats;

        private int m_FramesSinceRebuild = kRebuildFrames;
        private int m_RebuildsSinceLog;
        private bool m_StatsPending;

        /// <summary>Whether the last rebuild left any factors to apply.</summary>
        private bool m_Crowding;

        /// <summary>Attractions currently damped. For diagnostics.</summary>
        public int CrowdedAttractions { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Registration = World.GetOrCreateSystemManaged<VisitorRegistrationSystem>();
            m_Factors = new NativeHashMap<Entity, float>(256, Allocator.Persistent);
            m_Written = new NativeHashMap<Entity, int>(256, Allocator.Persistent);
            m_Stats = new NativeArray<int>(4, Allocator.Persistent);

            m_AttractionQuery = GetEntityQuery(
                ComponentType.ReadWrite<AttractivenessProvider>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            // Only chunks whose attractiveness was rewritten since this system last ran.
            m_AttractionQuery.SetChangedVersionFilter(ComponentType.ReadWrite<AttractivenessProvider>());

            m_AllAttractionsQuery = GetEntityQuery(
                ComponentType.ReadOnly<AttractivenessProvider>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_LeisureConfigQuery = GetEntityQuery(ComponentType.ReadOnly<LeisureConfigData>());
            m_PathfindParametersQuery = GetEntityQuery(ComponentType.ReadOnly<LeisurePathfindParametersData>());
            m_EconomyParametersQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        /// <summary>The last job of this system: every reader and writer of the maps chains to it.</summary>
        private JobHandle m_LastJob;

        protected override void OnDestroy()
        {
            m_LastJob.Complete();

            if (m_Factors.IsCreated)
            {
                m_Factors.Dispose();
            }

            if (m_Written.IsCreated)
            {
                m_Written.Dispose();
            }

            if (m_Stats.IsCreated)
            {
                m_Stats.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Keys name entities in the old world.
            m_LastJob.Complete();
            m_Factors.Clear();
            m_Written.Clear();
            m_Crowding = false;
            m_StatsPending = false;
            m_FramesSinceRebuild = kRebuildFrames;
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (++m_FramesSinceRebuild >= kRebuildFrames)
            {
                m_FramesSinceRebuild = 0;

                // Only this system's own jobs touch the maps. CompleteDependency here also waited
                // for the game's attraction jobs of the current frame (up to 169 ms).
                m_LastJob.Complete();
                ReportLastRebuild(settings);
                ScheduleRebuild(settings);
            }

            int historic = settings != null
                ? math.clamp(settings.HistoricBuildingAttractiveness, 0, kMaxHistoricValue)
                : 0;

            if (!m_Crowding && historic <= 0)
            {
                return;
            }

            Dependency = JobChunkExtensions.Schedule(new ApplyJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_ProviderType = GetComponentTypeHandle<AttractivenessProvider>(),
                m_BuildingType = GetComponentTypeHandle<Building>(isReadOnly: true),
                m_Factors = m_Factors,
                m_Written = m_Written,
                m_HistoricValue = historic
            }, m_AttractionQuery, Dependency);
            m_LastJob = Dependency;
        }

        /// <summary>
        /// Schedules the factor rebuild, or clears the factors when crowding is off or the game's
        /// leisure configuration is missing.
        /// </summary>
        private void ScheduleRebuild(TourismOverhaulSetting settings)
        {
            if (settings == null || !settings.EnableAttractionCrowding
                || m_LeisureConfigQuery.IsEmptyIgnoreFilter || m_AllAttractionsQuery.IsEmptyIgnoreFilter)
            {
                // The game rewrites every value within 256 frames; nothing else to undo. m_Written
                // is otherwise kept across rebuilds: it is the guard against damping a value twice.
                if (m_Crowding)
                {
                    m_Written.Clear();
                }

                m_Factors.Clear();
                m_Crowding = false;
                CrowdedAttractions = 0;
                return;
            }

            float hardCap = m_PathfindParametersQuery.IsEmptyIgnoreFilter
                ? kDefaultHardCap
                : m_PathfindParametersQuery.GetSingleton<LeisurePathfindParametersData>().m_CapacityHardCapMultiplier;
            float mixedRent = m_EconomyParametersQuery.IsEmptyIgnoreFilter
                ? 0f
                : m_EconomyParametersQuery.GetSingleton<EconomyParameterData>().m_MixedBuildingCompanyRentPercentage;

            NativeHashMap<Entity, int> sightseers = m_Registration.GetUnlistedSightseers(out JobHandle registered);

            // Safe on the main thread: OnUpdate has just completed this system's last job.
            m_Factors.Clear();
            m_Stats[0] = 0;
            m_Stats[1] = 0;
            m_Stats[2] = 0;
            m_Stats[3] = 1000;

            JobHandle rebuilt = JobChunkExtensions.Schedule(new RebuildJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_PrefabType = GetComponentTypeHandle<PrefabRef>(isReadOnly: true),
                m_Visits = new VisitLocationContext
                {
                    m_LocationVisitors = GetBufferLookup<LocationVisitor>(isReadOnly: true),
                    m_RideVisitors = GetBufferLookup<RideVisitors>(isReadOnly: true),
                    m_InstalledUpgrades = GetBufferLookup<InstalledUpgrade>(isReadOnly: true),
                    m_PropertyRenters = GetComponentLookup<PropertyRenter>(isReadOnly: true),
                    m_PrefabRefs = GetComponentLookup<PrefabRef>(isReadOnly: true),
                    m_VisitLocationDatas = GetComponentLookup<VisitLocationData>(isReadOnly: true),
                    m_AmusementRideDatas = GetComponentLookup<AmusementRideData>(isReadOnly: true),
                    m_VisitLocationPerCellDatas = GetComponentLookup<VisitLocationPerCellData>(isReadOnly: true),
                    m_BuildingPrefabDatas = GetComponentLookup<BuildingData>(isReadOnly: true),
                    m_BuildingPropertyDatas = GetComponentLookup<BuildingPropertyData>(isReadOnly: true),
                    m_MixedBuildingCompanyRentPercentage = mixedRent
                },
                m_Renters = GetBufferLookup<Renter>(isReadOnly: true),
                m_LeisureProviders = GetComponentLookup<Game.Buildings.LeisureProvider>(isReadOnly: true),
                m_LeisureConfig = m_LeisureConfigQuery.GetSingleton<LeisureConfigData>(),
                m_HardCap = hardCap,
                m_Sightseers = sightseers,
                m_Factors = m_Factors,
                m_Stats = m_Stats
            }, m_AllAttractionsQuery, JobHandle.CombineDependencies(Dependency, registered));

            m_Registration.AddSightseerReader(rebuilt);
            Dependency = rebuilt;
            m_LastJob = rebuilt;
            m_Crowding = true;
            m_StatsPending = true;
        }

        /// <summary>Publishes the last rebuild's figures, and logs them every eighth rebuild.</summary>
        private void ReportLastRebuild(TourismOverhaulSetting settings)
        {
            if (!m_StatsPending)
            {
                return;
            }

            m_StatsPending = false;
            CrowdedAttractions = m_Stats[1];

            if (settings != null && settings.DiagnosticLogging && ++m_RebuildsSinceLog >= 8)
            {
                m_RebuildsSinceLog = 0;
                Mod.Log.Info($"Attraction crowding: {m_Stats[1]} of {m_Stats[0]} attractions damped, "
                    + $"{m_Stats[2]} of them at or past the hard cap and at the floor; strongest "
                    + $"damping to {m_Stats[3] / 1000f:P0} of normal appeal.");
            }
        }

        /// <summary>
        /// Recomputes every attraction's factor from its visitors and capacity. Single-threaded:
        /// it fills one map, every 1,024 frames, over the city's attractions.
        /// </summary>
        [BurstCompile]
        private struct RebuildJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            public VisitLocationContext m_Visits;
            [ReadOnly] public BufferLookup<Renter> m_Renters;
            [ReadOnly] public ComponentLookup<Game.Buildings.LeisureProvider> m_LeisureProviders;
            [ReadOnly] public NativeHashMap<Entity, int> m_Sightseers;
            public LeisureConfigData m_LeisureConfig;
            public float m_HardCap;

            public NativeHashMap<Entity, float> m_Factors;
            public NativeArray<int> m_Stats;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);

                m_Stats[0] += entities.Length;

                for (int i = 0; i < entities.Length; i++)
                {
                    if (!TryGetFactor(entities[i], prefabs[i].m_Prefab, out float factor, out bool atCap)
                        || factor >= 0.999f)
                    {
                        continue;
                    }

                    m_Factors[entities[i]] = factor;
                    m_Stats[1]++;
                    m_Stats[2] += atCap ? 1 : 0;
                    m_Stats[3] = math.min(m_Stats[3], (int)math.round(factor * 1000f));
                }
            }

            private bool TryGetFactor(Entity building, Entity prefab, out float factor, out bool atCap)
            {
                factor = 1f;
                atCap = false;

                // The visit location's own count and capacity. A commercial building's capacity
                // belongs to the leisure company renting it, as in the leisure search.
                Entity provider = building;
                Entity providerPrefab = prefab;
                if (LeisureUtils.TryGetRenterLeisureProvider(building, ref m_Renters, ref m_LeisureProviders,
                        ref m_Visits.m_PrefabRefs, out Entity renter, out Entity renterPrefab))
                {
                    provider = renter;
                    providerPrefab = renterPrefab;
                }

                if (LeisureUtils.TryGetProviderVisitors(provider, providerPrefab, ref m_Visits,
                        out int visitors, out int capacity))
                {
                    float occupancy = visitors / (float)capacity;

                    if (occupancy >= m_HardCap)
                    {
                        factor = kMinimumFactor;
                        atCap = true;
                    }
                    else
                    {
                        factor = math.max(kMinimumFactor, LeisureUtils.GetOccupancyValue(in m_LeisureConfig, occupancy));
                    }

                    return true;
                }

                // Fallback: a list with no capacity, or no list at all and the sightseers
                // VisitorRegistrationSystem counted standing there.
                if (m_Visits.m_LocationVisitors.TryGetBuffer(building, out DynamicBuffer<LocationVisitor> listed))
                {
                    visitors = LeisureUtils.CountPresent(building, listed, ref m_Visits.m_RideVisitors);
                }
                else if (!m_Sightseers.TryGetValue(building, out visitors))
                {
                    return false;
                }

                if (visitors <= 0)
                {
                    return false;
                }

                int2 lot = m_Visits.m_BuildingPrefabDatas.TryGetComponent(prefab, out BuildingData data)
                    ? data.m_LotSize
                    : new int2(1, 1);
                int lotCapacity = math.max(1, lot.x * lot.y) * kVisitorsPerLotCell * kCrowdTolerance;

                factor = math.max(kMinimumFactor, 1f / (1f + (float)visitors / lotCapacity));
                return true;
            }
        }

        /// <summary>
        /// Raises freshly rewritten historic buildings to the historic bonus, then damps freshly
        /// rewritten attractiveness by each attraction's factor.
        /// </summary>
        [BurstCompile]
        private struct ApplyJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            public ComponentTypeHandle<AttractivenessProvider> m_ProviderType;
            [ReadOnly] public ComponentTypeHandle<Building> m_BuildingType;
            [ReadOnly] public NativeHashMap<Entity, float> m_Factors;
            public NativeHashMap<Entity, int> m_Written;
            public int m_HistoricValue;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<AttractivenessProvider> providers = chunk.GetNativeArray(ref m_ProviderType);
                NativeArray<Building> buildings = m_HistoricValue > 0 && chunk.Has(ref m_BuildingType)
                    ? chunk.GetNativeArray(ref m_BuildingType)
                    : default;

                for (int i = 0; i < entities.Length; i++)
                {
                    bool damped = m_Factors.TryGetValue(entities[i], out float factor);

                    // Fully qualified: Game.Prefabs has its own BuildingFlags, with other values.
                    bool historic = buildings.IsCreated
                        && (buildings[i].m_Flags & Game.Buildings.BuildingFlags.Historical) != 0;

                    if (!damped && !historic)
                    {
                        continue;
                    }

                    int current = providers[i].m_Attractiveness;

                    // Already adjusted by this system, and not rewritten since.
                    if (m_Written.TryGetValue(entities[i], out int written) && written == current)
                    {
                        continue;
                    }

                    // Never lower what a building already provides: a historic building with an
                    // authored attraction keeps its own value if that is higher.
                    int value = historic ? math.max(current, m_HistoricValue) : current;

                    // Nothing to damp below 1, and max(1, ...) would otherwise raise a zero.
                    if (damped && value > 1)
                    {
                        value = math.max(1, (int)math.round(value * factor));
                    }

                    if (value == current)
                    {
                        continue;
                    }

                    providers[i] = new AttractivenessProvider { m_Attractiveness = value };
                    m_Written[entities[i]] = value;
                }
            }
        }
    }
}
