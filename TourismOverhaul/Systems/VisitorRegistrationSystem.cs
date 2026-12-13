using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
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
    /// Puts visitors who are standing in a park or leisure building on its visitor list when the
    /// game has left them off it. Without this, busy parks show 0 visitors.
    ///
    /// HOW GAME 1.7 COUNTS
    ///
    /// The visitor figure in a building's info panel, its "Too crowded" icon, the occupancy that
    /// scores each visit (LeisureSystem), and the capacity penalty in the leisure search all read
    /// the building's LocationVisitor buffer (LeisureUtils.CountPresent). A citizen is added in one
    /// place only: CitizenTravelPurposeSystem.SetPresentVisitor, when the citizen arrives with
    /// TravelPurpose Leisure. The same pass then removes the TravelPurpose. The citizen comes off
    /// the list on leaving, through VisitorLeftEvent, which every leaving path raises while
    /// CurrentVisit is enabled (ResidentAISystem.SetTarget / SetDivert, ObjectEmergeSystem
    /// .ExitBuilding, CitizenBehaviorSystem, CitizenTravelPurposeSystem, the household remover).
    ///
    /// WHO IT MISSES
    ///
    ///   1. Tourists on an attractions trip (TravelPurpose VisitAttractions, 30% of tourist trips,
    ///      LeisureSystem.SelectLeisureType). CitizenTravelPurposeSystem only clears Arrived for
    ///      them and never adds them, so a park full of sightseers reads 0. With this mod's
    ///      tourist numbers that is most of a popular park.
    ///   2. Visitors briefly sent on an errand. A settled visitor that gets a new path runs
    ///      CheckPath, which can divert it to a shop next to its route (FindDivertTargets).
    ///      SetDivert sees ResidentFlags.Arrived, raises VisitorLeftEvent and drops CurrentBuilding.
    ///      Back at the park, ReachTarget restores CurrentBuilding, but the Leisure TravelPurpose
    ///      was spent on the first arrival, so the citizen is never listed again. The game's own
    ///      re-roll does this occasionally; ParkVisitorSpreadSystem's re-rolls made it common
    ///      enough to drain the count to zero.
    ///
    /// WHAT THIS DOES
    ///
    /// Every 512 frames, for each citizen whose CurrentBuilding has a LocationVisitor buffer and
    /// whose CurrentVisit is disabled, it adds the citizen to that buffer and enables CurrentVisit,
    /// exactly as SetPresentVisitor does, if the citizen is there as a visitor:
    ///   - on an attractions trip (case 1), or
    ///   - with no TravelPurpose, and its creature has arrived at that building (case 2).
    /// Whenever the citizen has a body (a CurrentTransport carrying a Resident), case 1 also
    /// requires that body to have arrived at that building. ResidentAISystem.SetTarget removes
    /// CurrentBuilding through a command buffer that plays back after this pass, but clears
    /// Arrived and retargets the creature at once, so a sightseer leaving in the frame of the pass
    /// would otherwise be listed at a building it has already left, with no VisitorLeftEvent to
    /// follow, because CurrentVisit was off when it left. A citizen with no body is inside.
    ///
    /// A building that is the citizen's home, hotel, temporary home (a homeless household's park)
    /// or workplace is never counted. Because
    /// CurrentVisit is enabled, the game's own leaving paths remove the entry again, so nothing
    /// here has to track departures. LocationVisitorMismatchSystem's invariant (listed exactly
    /// while CurrentVisit is enabled and CurrentBuilding names the building) is kept.
    ///
    /// The monthly park visitor statistic (ParkVisitorCounter) counts new attraction visits; a
    /// re-listed visitor (case 2) is not counted twice.
    ///
    /// SIGHTSEERS WHERE THERE IS NO LIST
    ///
    /// Plenty of attractions have no LocationVisitor buffer at all: a building with only an
    /// Attraction component (most landmarks) is never a visit location. The same pass tallies the
    /// case-1 sightseers standing at those, so AttractionCrowdingSystem can still damp them on
    /// the lot-area fallback (GetUnlistedSightseers). Nothing is written to those buildings.
    /// </summary>
    public partial class VisitorRegistrationSystem : GameSystemBase
    {
        private EntityQuery m_CitizenQuery;

        /// <summary>[0] attraction visitors added, [1] dropped visitors re-listed. Read a pass late.</summary>
        private NativeArray<int> m_Added;
        private JobHandle m_LastJob;

        private int m_PassesSinceLog;

        /// <summary>
        /// Sightseers standing at each attraction that has no visitor list, rebuilt every pass by
        /// ApplyJob. Read by AttractionCrowdingSystem's job; m_Readers holds those reads.
        /// </summary>
        private NativeHashMap<Entity, int> m_UnlistedSightseers;
        private JobHandle m_Readers;

        /// <summary>Visitors added on the last pass, for diagnostics.</summary>
        public int LastSightseers { get; private set; }

        /// <summary>Visitors re-listed on the last pass, for diagnostics.</summary>
        public int LastRelisted { get; private set; }

        /// <summary>512 frames: 512 passes a day, the cadence ParkVisitorSpreadSystem uses.</summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 512;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Added = new NativeArray<int>(2, Allocator.Persistent);
            m_UnlistedSightseers = new NativeHashMap<Entity, int>(64, Allocator.Persistent);

            // CurrentVisit is enableable; the ones wanted are the disabled ones, so the query must
            // see past the enabled state.
            m_CitizenQuery = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<Citizen, CurrentBuilding, CurrentVisit>()
                .WithNone<Deleted, Temp>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);

            RequireForUpdate(m_CitizenQuery);
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Readers.Complete();

            if (m_Added.IsCreated)
            {
                m_Added.Dispose();
            }

            if (m_UnlistedSightseers.IsCreated)
            {
                m_UnlistedSightseers.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Keys name buildings in the old world.
            m_LastJob.Complete();
            m_Readers.Complete();
            m_Readers = default;
            m_UnlistedSightseers.Clear();
        }

        /// <summary>
        /// Sightseers standing at each attraction that has no LocationVisitor buffer, from the
        /// last pass. Read it only in a job scheduled after <paramref name="dependency"/>, and
        /// hand that job back through <see cref="AddSightseerReader"/>.
        /// </summary>
        internal NativeHashMap<Entity, int> GetUnlistedSightseers(out JobHandle dependency)
        {
            dependency = m_LastJob;
            return m_UnlistedSightseers;
        }

        /// <summary>Registers a job reading the map, so the next pass waits for it before rewriting.</summary>
        internal void AddSightseerReader(JobHandle reader)
        {
            m_Readers = JobHandle.CombineDependencies(m_Readers, reader);
        }

        protected override void OnUpdate()
        {
            // Last pass's figures; the job had 512 frames to finish.
            m_LastJob.Complete();
            LastSightseers = m_Added[0];
            LastRelisted = m_Added[1];
            m_Added[0] = 0;
            m_Added[1] = 0;

            if (Mod.Settings != null && Mod.Settings.DiagnosticLogging && ++m_PassesSinceLog >= 16)
            {
                m_PassesSinceLog = 0;
                Mod.Log.Info($"Visitor registration: listed {LastSightseers} sightseer(s) and "
                    + $"re-listed {LastRelisted} visitor(s) dropped by an errand on the last pass.");
            }

            NativeQueue<Registration> found = new NativeQueue<Registration>(Allocator.TempJob);

            JobHandle scanned = JobChunkExtensions.ScheduleParallel(new FindJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_CurrentBuildingType = GetComponentTypeHandle<CurrentBuilding>(isReadOnly: true),
                m_CurrentVisitType = GetComponentTypeHandle<CurrentVisit>(isReadOnly: true),
                m_TravelPurposeType = GetComponentTypeHandle<TravelPurpose>(isReadOnly: true),
                m_CurrentTransportType = GetComponentTypeHandle<CurrentTransport>(isReadOnly: true),
                m_HouseholdMemberType = GetComponentTypeHandle<HouseholdMember>(isReadOnly: true),
                m_WorkerType = GetComponentTypeHandle<Worker>(isReadOnly: true),
                m_LocationVisitors = GetBufferLookup<LocationVisitor>(isReadOnly: true),
                m_PropertyRenters = GetComponentLookup<PropertyRenter>(isReadOnly: true),
                m_TouristHouseholds = GetComponentLookup<TouristHousehold>(isReadOnly: true),
                m_HomelessHouseholds = GetComponentLookup<HomelessHousehold>(isReadOnly: true),
                m_Attractions = GetComponentLookup<AttractivenessProvider>(isReadOnly: true),
                m_Residents = GetComponentLookup<Game.Creatures.Resident>(isReadOnly: true),
                m_Targets = GetComponentLookup<Target>(isReadOnly: true),
                m_Found = found.AsParallelWriter()
            }, m_CitizenQuery, Dependency);

            // The map is rewritten here, so wait for AttractionCrowdingSystem's last read of it.
            JobHandle applied = new ApplyJob
            {
                m_Found = found,
                m_LocationVisitors = GetBufferLookup<LocationVisitor>(),
                m_CurrentVisits = GetComponentLookup<CurrentVisit>(),
                m_ParkVisitorCounters = GetComponentLookup<ParkVisitorCounter>(),
                m_FrameIndex = World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>().frameIndex,
                m_Added = m_Added,
                m_UnlistedSightseers = m_UnlistedSightseers
            }.Schedule(JobHandle.CombineDependencies(scanned, m_Readers));

            m_Readers = default;

            Dependency = found.Dispose(applied);
            m_LastJob = Dependency;
        }

        private enum Kind : byte
        {
            /// <summary>A sightseer to list: a new visit, counted in the park statistics.</summary>
            NewVisit,

            /// <summary>A visitor dropped by an errand, listed again but not counted again.</summary>
            Relisted,

            /// <summary>A sightseer at an attraction with no list: only tallied.</summary>
            Unlisted
        }

        private struct Registration
        {
            public Entity m_Citizen;
            public Entity m_Building;
            public Kind m_Kind;
        }

        [BurstCompile]
        private struct FindJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<CurrentBuilding> m_CurrentBuildingType;
            [ReadOnly] public ComponentTypeHandle<CurrentVisit> m_CurrentVisitType;
            [ReadOnly] public ComponentTypeHandle<TravelPurpose> m_TravelPurposeType;
            [ReadOnly] public ComponentTypeHandle<CurrentTransport> m_CurrentTransportType;
            [ReadOnly] public ComponentTypeHandle<HouseholdMember> m_HouseholdMemberType;
            [ReadOnly] public ComponentTypeHandle<Worker> m_WorkerType;
            [ReadOnly] public BufferLookup<LocationVisitor> m_LocationVisitors;
            [ReadOnly] public ComponentLookup<PropertyRenter> m_PropertyRenters;
            [ReadOnly] public ComponentLookup<TouristHousehold> m_TouristHouseholds;
            [ReadOnly] public ComponentLookup<HomelessHousehold> m_HomelessHouseholds;
            [ReadOnly] public ComponentLookup<AttractivenessProvider> m_Attractions;
            [ReadOnly] public ComponentLookup<Game.Creatures.Resident> m_Residents;
            [ReadOnly] public ComponentLookup<Target> m_Targets;

            public NativeQueue<Registration>.ParallelWriter m_Found;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                NativeArray<Entity> citizens = chunk.GetNativeArray(m_EntityType);
                NativeArray<CurrentBuilding> buildings = chunk.GetNativeArray(ref m_CurrentBuildingType);
                NativeArray<TravelPurpose> purposes = chunk.GetNativeArray(ref m_TravelPurposeType);
                NativeArray<CurrentTransport> transports = chunk.GetNativeArray(ref m_CurrentTransportType);
                NativeArray<HouseholdMember> members = chunk.GetNativeArray(ref m_HouseholdMemberType);
                NativeArray<Worker> workers = chunk.GetNativeArray(ref m_WorkerType);

                for (int i = 0; i < chunk.Count; i++)
                {
                    if (chunk.IsComponentEnabled(ref m_CurrentVisitType, i))
                    {
                        continue;
                    }

                    Entity building = buildings[i].m_CurrentBuilding;

                    if (building == Entity.Null)
                    {
                        continue;
                    }

                    bool listed = m_LocationVisitors.HasBuffer(building);

                    // Without a list, only a sightseer at an attraction is of interest.
                    if (!listed && !m_Attractions.HasComponent(building))
                    {
                        continue;
                    }

                    if (BelongsAt(members, workers, i, building))
                    {
                        continue;
                    }

                    Entity creature = transports.IsCreated ? transports[i].m_CurrentTransport : Entity.Null;
                    Kind kind;

                    if (purposes.IsCreated)
                    {
                        // Leisure is the game's own case, and every other purpose is not a visit.
                        // A body still out walking must have arrived here: see the class summary.
                        if (purposes[i].m_Purpose != Purpose.VisitAttractions
                            || (HasBody(creature) && !HasArrivedAt(creature, building)))
                        {
                            continue;
                        }

                        kind = listed ? Kind.NewVisit : Kind.Unlisted;
                    }
                    else if (listed && HasArrivedAt(creature, building))
                    {
                        kind = Kind.Relisted;
                    }
                    else
                    {
                        continue;
                    }

                    m_Found.Enqueue(new Registration
                    {
                        m_Citizen = citizens[i],
                        m_Building = building,
                        m_Kind = kind
                    });
                }
            }

            /// <summary>
            /// The building is where the citizen belongs, not a visit: its home, its tourist
            /// household's hotel, its homeless household's temporary home (a park, typically), or
            /// its workplace. Renters are resolved to the building they rent.
            /// </summary>
            private bool BelongsAt(NativeArray<HouseholdMember> members, NativeArray<Worker> workers,
                int i, Entity building)
            {
                if (members.IsCreated)
                {
                    Entity household = members[i].m_Household;

                    if (Property(household) == building)
                    {
                        return true;
                    }

                    if (m_TouristHouseholds.TryGetComponent(household, out TouristHousehold tourist)
                        && tourist.m_Hotel != Entity.Null && Property(tourist.m_Hotel) == building)
                    {
                        return true;
                    }

                    if (m_HomelessHouseholds.TryGetComponent(household, out HomelessHousehold homeless)
                        && homeless.m_TempHome != Entity.Null && Property(homeless.m_TempHome) == building)
                    {
                        return true;
                    }
                }

                return workers.IsCreated && Property(workers[i].m_Workplace) == building;
            }

            private Entity Property(Entity renter) =>
                renter != Entity.Null && m_PropertyRenters.TryGetComponent(renter, out PropertyRenter rented)
                    ? rented.m_Property
                    : renter;

            /// <summary>The citizen is out in the world as a resident creature, not inside.</summary>
            private bool HasBody(Entity creature) =>
                creature != Entity.Null && m_Residents.HasComponent(creature);

            /// <summary>The citizen's body has reached this building and is staying there.</summary>
            private bool HasArrivedAt(Entity creature, Entity building) =>
                creature != Entity.Null
                && m_Residents.TryGetComponent(creature, out Game.Creatures.Resident resident)
                && (resident.m_Flags & ResidentFlags.Arrived) != 0
                && m_Targets.TryGetComponent(creature, out Target target)
                && LeisureUtils.GetVisitLocation(target.m_Target, ref m_PropertyRenters) == building;
        }

        /// <summary>Single-threaded, as CitizenTravelPurposeSystem's ArriveJob is.</summary>
        [BurstCompile]
        private struct ApplyJob : IJob
        {
            public NativeQueue<Registration> m_Found;
            public BufferLookup<LocationVisitor> m_LocationVisitors;
            public ComponentLookup<CurrentVisit> m_CurrentVisits;
            public ComponentLookup<ParkVisitorCounter> m_ParkVisitorCounters;
            public uint m_FrameIndex;
            public NativeArray<int> m_Added;
            public NativeHashMap<Entity, int> m_UnlistedSightseers;

            public void Execute()
            {
                m_UnlistedSightseers.Clear();

                while (m_Found.TryDequeue(out Registration item))
                {
                    if (item.m_Kind == Kind.Unlisted)
                    {
                        m_UnlistedSightseers.TryGetValue(item.m_Building, out int running);
                        m_UnlistedSightseers[item.m_Building] = running + 1;
                        continue;
                    }

                    bool newVisit = item.m_Kind == Kind.NewVisit;
                    DynamicBuffer<LocationVisitor> visitors = m_LocationVisitors[item.m_Building];

                    if (!Contains(visitors, item.m_Citizen))
                    {
                        visitors.Add(new LocationVisitor { m_Visitor = item.m_Citizen });

                        if (newVisit && m_ParkVisitorCounters.TryGetComponent(item.m_Building, out ParkVisitorCounter counter))
                        {
                            counter.m_CurrentMonthVisitors = math.min(counter.m_CurrentMonthVisitors + 1, 2147483646);
                            counter.m_CurrentYearVisitors = math.min(counter.m_CurrentYearVisitors + 1, 2147483646);

                            if (counter.m_FirstVisitFrame == 0)
                            {
                                counter.m_FirstVisitFrame = m_FrameIndex;
                            }

                            m_ParkVisitorCounters[item.m_Building] = counter;
                        }

                        m_Added[newVisit ? 0 : 1]++;
                    }

                    m_CurrentVisits.SetComponentEnabled(item.m_Citizen, true);
                }
            }

            private static bool Contains(DynamicBuffer<LocationVisitor> visitors, Entity citizen)
            {
                for (int i = 0; i < visitors.Length; i++)
                {
                    if (visitors[i].m_Visitor == citizen)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }
}
