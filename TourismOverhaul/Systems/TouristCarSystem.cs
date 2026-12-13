using Game;
using Game.Agents;
using Game.Citizens;
using Game.Common;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Optionally stops arriving tourists bringing a car.
    ///
    /// HouseholdInitializeSystem gives a personal car to any household whose arrival point carries
    /// the Road flag (:193-227), with no probability attached:
    ///
    ///     if ((GetOutsideConnectionType(building, ...) &amp; OutsideConnectionTransferType.Road) != None)
    ///         ... CreateVehicle(...); AddComponent(car, new Owner(household)); AddBuffer&lt;OwnedVehicle&gt;(household);
    ///
    /// TouristFindTargetSystem then calls PathUtils.UpdateOwnedVehicleMethods (:111), which adds
    /// car routing for households that own one, so those tourists drive.
    ///
    /// Note the test reads the connection's flags rather than the mode the tourist was routed by.
    /// Outside connections are often multi-modal, so a connection flagged Road | Train hands a car
    /// to a tourist who arrived by train — which is why far more tourists drive than the road share
    /// of the arrival split would suggest.
    ///
    /// This thins them out instead of removing them wholesale: a share of arriving households keep
    /// their car and the rest fall back on public transport, taxis and walking, which the
    /// pathfinder already offers them.
    ///
    /// The decision is derived from the household's own identity rather than a running random
    /// draw, so it is stable. Re-rolling each pass would mean every household eventually lost its
    /// car, since a car once taken is never given back — the chance would decay to zero instead of
    /// holding at the configured share.
    ///
    /// Only a parked car is taken, and the household's OwnedVehicle buffer is removed only once
    /// every car in it is gone. HouseholdAndCitizenRemoveSystem deletes a household's cars through
    /// that buffer and nothing else, so dropping it while a car was out on the road left that car
    /// owned by nobody's buffer, outliving its household. A household still waiting on a moving car
    /// is kept in <see cref="m_Pending"/> and looked at again on each pass until it parks.
    ///
    /// Runs as Burst jobs. The scan only visits chunks whose OwnedVehicle changed since the last
    /// pass, which is where a car is handed out; the pending households are few and are read
    /// through lookups.
    /// </summary>
    public partial class TouristCarSystem : GameSystemBase
    {
        private EntityQuery m_TouristCarQuery;
        private EntityQuery m_AllTouristCarQuery;
        private EndFrameBarrier m_EndFrameBarrier;

        /// <summary>
        /// Households that are to lose their cars and still have one, from the scan until every
        /// car is gone. Read and written only by this system's jobs.
        /// </summary>
        private NativeParallelHashSet<Entity> m_Pending;

        /// <summary>The chance the last scan used. A change means every household is looked at again.</summary>
        private int m_LastChance = -1;

        private JobHandle m_LastJob;

        // 262144 frames per in-game day; 128 gives 2048 passes/day, so a car is taken away before
        // its owners have travelled far in it.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 128;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            m_Pending = new NativeParallelHashSet<Entity>(64, Allocator.Persistent);

            m_TouristCarQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<OwnedVehicle>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            // A household is handed its car by HouseholdInitializeSystem adding the buffer, which
            // moves it to a chunk whose OwnedVehicle has changed. Keepers never change after that.
            m_TouristCarQuery.SetChangedVersionFilter(ComponentType.ReadOnly<OwnedVehicle>());

            // The same, unfiltered, for a pass after the chance setting moves.
            m_AllTouristCarQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<OwnedVehicle>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Pending.Dispose();
            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(
            Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Entities from the last world mean nothing in this one. Every chunk in the new world
            // is new, so the filtered scan sees every household anyway.
            m_LastJob.Complete();
            m_Pending.Clear();
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null)
            {
                return;
            }

            int chance = math.clamp(settings.TouristCarChance, 0, 100);

            if (chance >= 100)
            {
                m_LastChance = chance;
                return;
            }

            // Households the last scan passed over as keepers may not be keepers any more.
            EntityQuery query = chance != m_LastChance ? m_AllTouristCarQuery : m_TouristCarQuery;
            m_LastChance = chance;

            // m_Pending is this system's own, so its last writer is chained explicitly.
            JobHandle job = JobHandle.CombineDependencies(Dependency, m_LastJob);

            if (!query.IsEmptyIgnoreFilter)
            {
                job = new ScanJob
                {
                    m_EntityType = GetEntityTypeHandle(),
                    m_Chance = chance,
                    m_Pending = m_Pending,
                }.Schedule(query, job);
            }

            job = new RemoveJob
            {
                m_OwnedVehicles = GetBufferLookup<OwnedVehicle>(isReadOnly: true),
                m_ParkedCars = GetComponentLookup<ParkedCar>(isReadOnly: true),
                m_Deleted = GetComponentLookup<Deleted>(isReadOnly: true),
                m_MovingAway = GetComponentLookup<MovingAway>(isReadOnly: true),
                m_Entities = GetEntityStorageInfoLookup(),
                m_Pending = m_Pending,
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
            }.Schedule(job);

            m_EndFrameBarrier.AddJobHandleForProducer(job);
            m_LastJob = job;
            Dependency = job;
        }

        /// <summary>
        /// Whether this household is one of the ones that keeps its car.
        ///
        /// Derived from the entity's own index and version, so the same household always gets the
        /// same answer. A fresh random draw each pass would look right for a moment and then decay:
        /// every household would eventually roll badly once, and a car taken is never returned.
        /// </summary>
        private static bool KeepsCar(Entity household, int chancePercent)
        {
            if (chancePercent <= 0)
            {
                return false;
            }

            uint hash = math.hash(new int2(household.Index, household.Version));

            return (int)(hash % 100u) < chancePercent;
        }

        /// <summary>Marks every household in the visited chunks that does not keep its car.</summary>
        [BurstCompile]
        private struct ScanJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            public int m_Chance;
            public NativeParallelHashSet<Entity> m_Pending;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> households = chunk.GetNativeArray(m_EntityType);

                for (int i = 0; i < households.Length; i++)
                {
                    if (!KeepsCar(households[i], m_Chance))
                    {
                        m_Pending.Add(households[i]);
                    }
                }
            }
        }

        /// <summary>
        /// Takes the parked cars of every marked household, and removes its OwnedVehicle once no
        /// car is left in it. A household that has left the query, or whose buffer has gone, is
        /// forgotten.
        /// </summary>
        [BurstCompile]
        private struct RemoveJob : IJob
        {
            [ReadOnly] public BufferLookup<OwnedVehicle> m_OwnedVehicles;
            [ReadOnly] public ComponentLookup<ParkedCar> m_ParkedCars;
            [ReadOnly] public ComponentLookup<Deleted> m_Deleted;
            [ReadOnly] public ComponentLookup<MovingAway> m_MovingAway;
            [ReadOnly] public EntityStorageInfoLookup m_Entities;
            public NativeParallelHashSet<Entity> m_Pending;
            public EntityCommandBuffer m_CommandBuffer;

            public void Execute()
            {
                if (m_Pending.IsEmpty)
                {
                    return;
                }

                NativeArray<Entity> households = m_Pending.ToNativeArray(Allocator.Temp);

                for (int h = 0; h < households.Length; h++)
                {
                    Entity household = households[h];

                    if (!m_OwnedVehicles.TryGetBuffer(household, out DynamicBuffer<OwnedVehicle> owned)
                        || m_Deleted.HasComponent(household)
                        || m_MovingAway.HasComponent(household))
                    {
                        m_Pending.Remove(household);
                        continue;
                    }

                    bool carLeft = false;

                    for (int v = 0; v < owned.Length; v++)
                    {
                        Entity vehicle = owned[v].m_Vehicle;

                        // Already gone, or going: nothing to wait for.
                        if (vehicle == Entity.Null || !m_Entities.Exists(vehicle) || m_Deleted.HasComponent(vehicle))
                        {
                            continue;
                        }

                        // Only take a car that is sitting still. Deleting one mid-journey would
                        // strand its passengers, so the household waits for it to park.
                        if (!m_ParkedCars.HasComponent(vehicle))
                        {
                            carLeft = true;
                            continue;
                        }

                        m_CommandBuffer.AddComponent<Deleted>(vehicle);
                    }

                    if (carLeft)
                    {
                        continue;
                    }

                    // Drop the buffer so the pathfinder stops offering car routes. The game
                    // re-adds it if a household ever acquires another vehicle.
                    m_CommandBuffer.RemoveComponent<OwnedVehicle>(household);
                    m_Pending.Remove(household);
                }

                households.Dispose();
            }
        }
    }
}
