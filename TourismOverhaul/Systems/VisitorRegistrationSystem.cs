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
    /// A building that is the citizen's home, hotel or workplace is never counted. Because
    /// CurrentVisit is enabled, the game's own leaving paths remove the entry again, so nothing
    /// here has to track departures. LocationVisitorMismatchSystem's invariant (listed exactly
    /// while CurrentVisit is enabled and CurrentBuilding names the building) is kept.
    ///
    /// The monthly park visitor statistic (ParkVisitorCounter) counts new attraction visits; a
    /// re-listed visitor (case 2) is not counted twice.
    /// </summary>
    public partial class VisitorRegistrationSystem : GameSystemBase
    {
        private EntityQuery m_CitizenQuery;

        /// <summary>[0] attraction visitors added, [1] dropped visitors re-listed. Read a pass late.</summary>
        private NativeArray<int> m_Added;
        private JobHandle m_LastJob;

        private int m_PassesSinceLog;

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

            if (m_Added.IsCreated)
            {
                m_Added.Dispose();
            }

            base.OnDestroy();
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
                m_Residents = GetComponentLookup<Game.Creatures.Resident>(isReadOnly: true),
                m_Targets = GetComponentLookup<Target>(isReadOnly: true),
                m_Found = found.AsParallelWriter()
            }, m_CitizenQuery, Dependency);

            JobHandle applied = new ApplyJob
            {
                m_Found = found,
                m_LocationVisitors = GetBufferLookup<LocationVisitor>(),
                m_CurrentVisits = GetComponentLookup<CurrentVisit>(),
                m_ParkVisitorCounters = GetComponentLookup<ParkVisitorCounter>(),
                m_FrameIndex = World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>().frameIndex,
                m_Added = m_Added
            }.Schedule(scanned);

            Dependency = found.Dispose(applied);
            m_LastJob = Dependency;
        }

        private struct Registration
        {
            public Entity m_Citizen;
            public Entity m_Building;
            public bool m_NewVisit;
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

                    if (building == Entity.Null || !m_LocationVisitors.HasBuffer(building))
                    {
                        continue;
                    }

                    // Home, hotel and workplace are where the citizen belongs, not a visit.
                    if (members.IsCreated && Property(members[i].m_Household) == building)
                    {
                        continue;
                    }

                    if (workers.IsCreated && Property(workers[i].m_Workplace) == building)
                    {
                        continue;
                    }

                    bool newVisit;

                    if (purposes.IsCreated)
                    {
                        // Leisure is the game's own case, and every other purpose is not a visit.
                        if (purposes[i].m_Purpose != Purpose.VisitAttractions)
                        {
                            continue;
                        }

                        newVisit = true;
                    }
                    else if (transports.IsCreated && HasArrivedAt(transports[i].m_CurrentTransport, building))
                    {
                        newVisit = false;
                    }
                    else
                    {
                        continue;
                    }

                    m_Found.Enqueue(new Registration
                    {
                        m_Citizen = citizens[i],
                        m_Building = building,
                        m_NewVisit = newVisit
                    });
                }
            }

            private Entity Property(Entity renter) =>
                renter != Entity.Null && m_PropertyRenters.TryGetComponent(renter, out PropertyRenter rented)
                    ? rented.m_Property
                    : renter;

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

            public void Execute()
            {
                while (m_Found.TryDequeue(out Registration item))
                {
                    DynamicBuffer<LocationVisitor> visitors = m_LocationVisitors[item.m_Building];

                    if (!Contains(visitors, item.m_Citizen))
                    {
                        visitors.Add(new LocationVisitor { m_Visitor = item.m_Citizen });

                        if (item.m_NewVisit && m_ParkVisitorCounters.TryGetComponent(item.m_Building, out ParkVisitorCounter counter))
                        {
                            counter.m_CurrentMonthVisitors = math.min(counter.m_CurrentMonthVisitors + 1, 2147483646);
                            counter.m_CurrentYearVisitors = math.min(counter.m_CurrentYearVisitors + 1, 2147483646);

                            if (counter.m_FirstVisitFrame == 0)
                            {
                                counter.m_FirstVisitFrame = m_FrameIndex;
                            }

                            m_ParkVisitorCounters[item.m_Building] = counter;
                        }

                        m_Added[item.m_NewVisit ? 0 : 1]++;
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
