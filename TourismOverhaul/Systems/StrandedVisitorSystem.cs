using Game;
using Game.Agents;
using Game.Citizens;
using Game.Common;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Sends home tourist parties left sitting inside an outside connection with nothing to do.
    ///
    /// Before LandHomewardPassengers gave them MovingAway, a cruise party that sailed home was set
    /// down in the ship's outside connection as an ordinary tourist with a hotel and no trip, and
    /// stayed there: every few seconds it tried to reach an attraction or a leisure spot from the
    /// map edge and failed at the cost limit. In a 665k save that was about a hundred citizens,
    /// each failing 55 times in three minutes, using 8.7% of all route search work. Those parties
    /// lost their CruisePassenger tag before the fix, so the fix cannot reach them; this does.
    ///
    /// The test has to leave alone the visitors who are meant to be there. The cruise queue creates
    /// arrivals at the same connection, and any visitor arriving by sea starts in one. Those are
    /// LodgingSeekers until they are given a hotel, and once they have one they leave for it. So a
    /// party counts as stranded only when all of these hold, on two passes at least
    /// <see cref="kStrandedFrames"/> apart:
    ///
    ///   - a tourist household with a hotel (not a LodgingSeeker), not already moving away, and not
    ///     a cruise party the voyage system is still managing;
    ///   - every one of its citizens inside a building that is an outside connection.
    ///
    /// Stranded parties get MovingAway to the connection they are in, which completes on the spot,
    /// the same departure the voyage system gives a party written off at the deadline.
    ///
    /// The pass is a Burst job. It used to walk every tourist household on the main thread, which
    /// first had to wait for every job writing HouseholdCitizen and CurrentBuilding. The job's
    /// result is taken up on the next pass, 4096 frames on, which is what the log line reports.
    /// </summary>
    public partial class StrandedVisitorSystem : GameSystemBase
    {
        /// <summary>How long a party must stay stranded before it is sent home: 1.5 in-game hours.</summary>
        private const uint kStrandedFrames = 16384;

        private EntityQuery m_TouristQuery;
        private EndFrameBarrier m_EndFrameBarrier;

        /// <summary>Household to the frame it was first seen stranded.</summary>
        private NativeParallelHashMap<Entity, uint> m_FirstSeen;

        /// <summary>The same, as the job in flight finds it; swapped in when the job is taken up.</summary>
        private NativeParallelHashMap<Entity, uint> m_StillStranded;

        /// <summary>Parties the job in flight sent home, for the log line.</summary>
        private NativeArray<int> m_Sent;

        private JobHandle m_LastJob;
        private bool m_JobPending;

        private Game.Simulation.SimulationSystem m_SimulationSystem;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            m_SimulationSystem = World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>();
            m_FirstSeen = new NativeParallelHashMap<Entity, uint>(64, Allocator.Persistent);
            m_StillStranded = new NativeParallelHashMap<Entity, uint>(64, Allocator.Persistent);
            m_Sent = new NativeArray<int>(1, Allocator.Persistent);

            m_TouristQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<HouseholdCitizen>(),
                ComponentType.Exclude<LodgingSeeker>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Components.CruisePassenger>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_FirstSeen.Dispose();
            m_StillStranded.Dispose();
            m_Sent.Dispose();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            // Scheduled 4096 frames ago; this only takes up what it found.
            m_LastJob.Complete();

            if (m_JobPending)
            {
                m_JobPending = false;

                // Only parties seen stranded on that pass keep their clock; anyone who left starts
                // over.
                (m_FirstSeen, m_StillStranded) = (m_StillStranded, m_FirstSeen);

                if (m_Sent[0] > 0)
                {
                    Mod.Log.Info(
                        $"Sent home {m_Sent[0]} tourist parties that had been sitting in an outside connection "
                        + "with a hotel and nothing to do for over 1.5 in-game hours.");
                }
            }

            if (m_TouristQuery.IsEmptyIgnoreFilter)
            {
                m_FirstSeen.Clear();
                return;
            }

            m_Sent[0] = 0;
            m_StillStranded.Clear();

            JobHandle job = new StrandedJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_CitizenType = GetBufferTypeHandle<HouseholdCitizen>(isReadOnly: true),
                m_Buildings = GetComponentLookup<CurrentBuilding>(isReadOnly: true),
                m_Connections = GetComponentLookup<Game.Objects.OutsideConnection>(isReadOnly: true),
                m_FirstSeen = m_FirstSeen,
                m_StillStranded = m_StillStranded,
                m_Sent = m_Sent,
                m_Frame = m_SimulationSystem.frameIndex,
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
            }.Schedule(m_TouristQuery, Dependency);

            m_EndFrameBarrier.AddJobHandleForProducer(job);
            m_LastJob = job;
            m_JobPending = true;
            Dependency = job;
        }

        protected override void OnGameLoadingComplete(
            Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Households and frames from the last world mean nothing in this one.
            m_LastJob.Complete();
            m_JobPending = false;
            m_FirstSeen.Clear();
            m_StillStranded.Clear();
        }

        /// <summary>
        /// Notes each stranded party's first sighting into m_StillStranded, and sends home those
        /// first seen at least kStrandedFrames ago. Single-threaded: it writes a shared map.
        /// </summary>
        [BurstCompile]
        private struct StrandedJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            [ReadOnly] public ComponentLookup<CurrentBuilding> m_Buildings;
            [ReadOnly] public ComponentLookup<Game.Objects.OutsideConnection> m_Connections;
            [ReadOnly] public NativeParallelHashMap<Entity, uint> m_FirstSeen;
            public NativeParallelHashMap<Entity, uint> m_StillStranded;
            public NativeArray<int> m_Sent;
            public uint m_Frame;
            public EntityCommandBuffer m_CommandBuffer;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> households = chunk.GetNativeArray(m_EntityType);
                BufferAccessor<HouseholdCitizen> citizens = chunk.GetBufferAccessor(ref m_CitizenType);

                for (int i = 0; i < households.Length; i++)
                {
                    if (!IsStranded(citizens[i], out Entity connection))
                    {
                        continue;
                    }

                    Entity household = households[i];

                    if (!m_FirstSeen.TryGetValue(household, out uint firstSeen))
                    {
                        m_StillStranded.TryAdd(household, m_Frame);
                        continue;
                    }

                    if (m_Frame - firstSeen < kStrandedFrames)
                    {
                        m_StillStranded.TryAdd(household, firstSeen);
                        continue;
                    }

                    m_CommandBuffer.AddComponent(household, new MovingAway
                    {
                        m_Target = connection,
                        m_Reason = MoveAwayReason.None
                    });
                    m_Sent[0]++;
                }
            }

            /// <summary>Every citizen of the party inside the same outside connection building.</summary>
            private bool IsStranded(DynamicBuffer<HouseholdCitizen> citizens, out Entity connection)
            {
                connection = Entity.Null;

                if (citizens.Length == 0)
                {
                    return false;
                }

                for (int i = 0; i < citizens.Length; i++)
                {
                    if (!m_Buildings.TryGetComponent(citizens[i].m_Citizen, out CurrentBuilding building)
                        || !m_Connections.HasComponent(building.m_CurrentBuilding)
                        || (connection != Entity.Null && building.m_CurrentBuilding != connection))
                    {
                        return false;
                    }

                    connection = building.m_CurrentBuilding;
                }

                return true;
            }
        }
    }
}
