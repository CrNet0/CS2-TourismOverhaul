using Game;
using Game.Agents;
using Game.Citizens;
using Game.Common;
using Game.Simulation;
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
    /// Fix C — real length of stay.
    ///
    /// Vanilla defect (see docs/TOURISM-DIAGNOSIS.md, Finding 4):
    /// TouristHousehold.m_LeavingTime is written as 0 by TouristSpawnSystem and
    /// HouseholdInitializeSystem, is serialized, and is never read by any system.
    /// TourismSystem.GetTouristRandomStay() returns 262144 (one in-game day) and is never called.
    /// Both are unfinished stubs. The only departure logic is TouristLeaveSystem, which evicts
    /// tourists without a hotel each evening and tourists who cannot pay. A tourist who has a room
    /// and money therefore stays indefinitely.
    ///
    /// This system implements the missing mechanic using the field the base game already declares
    /// and serializes, so no new saved state is introduced. It only manages tourists who hold a
    /// hotel room; day-trippers without lodging are left entirely to the native
    /// TouristLeaveSystem, so no native behaviour is suppressed.
    ///
    /// The pass runs as a Burst job scheduled after the jobs that write TouristHousehold. On the
    /// main thread it had to wait for all of them first — including every job that merely reads the
    /// component, because it writes — which measured 83 ms per update, up to 365 ms.
    ///
    /// Each pass visits one sixteenth of tourist households, the UpdateFrame slot native
    /// TouristLeaveSystem picks for the same frame (TouristLeaveSystem:142, skipping the rest at
    /// :49). Every household is still seen every 16 x 512 = 8192 frames, about 1/32 of an in-game
    /// day, which is far finer than a stay: no stay is shorter than a quarter of a day.
    /// </summary>
    public partial class TouristStaySystem : GameSystemBase
    {
        /// <summary>Simulation frames in one in-game day, per TourismSystem.GetTouristRandomStay.</summary>
        private const uint kFramesPerDay = 262144u;

        private EntityQuery m_TouristHouseholdQuery;
        private SimulationSystem m_SimulationSystem;
        private EndFrameBarrier m_EndFrameBarrier;

        // 512 gives 512 updates/day, matching native TouristLeaveSystem's cadence.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 512;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();

            // TouristHousehold is read-only in the query: the job reads and writes it through a
            // lookup, so only the chunks it actually changes are marked changed.
            m_TouristHouseholdQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<HouseholdCitizen>(),
                ComponentType.ReadOnly<UpdateFrame>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            RequireForUpdate(m_TouristHouseholdQuery);
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;
            if (settings == null || !settings.FixLengthOfStay)
            {
                return;
            }

            uint frame = m_SimulationSystem.frameIndex;

            JobHandle job = new StayJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_UpdateFrameType = GetSharedComponentTypeHandle<UpdateFrame>(),
                // Read-write, because m_LeavingTime is written back through it. Writing through the
                // lookup rather than a read-write chunk array leaves a chunk whose households need
                // no change untouched, instead of marking every chunk changed on every pass.
                m_Tourists = GetComponentLookup<TouristHousehold>(isReadOnly: false),
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer().AsParallelWriter(),
                m_UpdateFrameIndex = SimulationUtils.GetUpdateFrameWithInterval(
                    frame, (uint)GetUpdateInterval(SystemUpdatePhase.GameSimulation), 16),
                m_Frame = frame,
                m_AverageStayFrames = (uint)math.max(1, settings.AverageStayDays) * kFramesPerDay,
                m_Seed = math.max(1u, frame * 2654435761u + 1013904223u),
            }.ScheduleParallel(m_TouristHouseholdQuery, Dependency);

            m_EndFrameBarrier.AddJobHandleForProducer(job);
            Dependency = job;
        }

        [BurstCompile]
        private struct StayJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public SharedComponentTypeHandle<UpdateFrame> m_UpdateFrameType;

            // Safe in parallel: each household is read and written only by the chunk holding it.
            [NativeDisableParallelForRestriction] public ComponentLookup<TouristHousehold> m_Tourists;
            public EntityCommandBuffer.ParallelWriter m_CommandBuffer;
            public uint m_UpdateFrameIndex;
            public uint m_Frame;
            public uint m_AverageStayFrames;
            public uint m_Seed;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (chunk.GetSharedComponent(m_UpdateFrameType).m_Index != m_UpdateFrameIndex)
                {
                    return;
                }

                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);

                // One stream per chunk. The stay lengths only need to be spread, not reproduced.
                Random random = Random.CreateFromIndex(m_Seed + (uint)unfilteredChunkIndex);

                for (int j = 0; j < chunk.Count; j++)
                {
                    Entity household = entities[j];
                    TouristHousehold tourist = m_Tourists[household];

                    // No room booked yet: native TouristLeaveSystem owns this case.
                    if (tourist.m_Hotel == Entity.Null)
                    {
                        // Clear any stale timer so a re-booking gets a fresh stay.
                        if (tourist.m_LeavingTime != 0u)
                        {
                            tourist.m_LeavingTime = 0u;
                            m_Tourists[household] = tourist;
                        }

                        continue;
                    }

                    if (tourist.m_LeavingTime == 0u)
                    {
                        // Just checked in — decide how long they are here for.
                        tourist.m_LeavingTime = m_Frame + GetStayLength(ref random, m_AverageStayFrames);
                        m_Tourists[household] = tourist;
                        continue;
                    }

                    if (m_Frame >= tourist.m_LeavingTime)
                    {
                        // Stay is over. MoveAwayReason.None marks an ordinary departure rather
                        // than one of the native failure reasons.
                        CitizenUtils.HouseholdMoveAway(
                            m_CommandBuffer, unfilteredChunkIndex, household, MoveAwayReason.None);
                    }
                }
            }
        }

        /// <summary>
        /// Stay length spread across roughly half to one and a half times the configured average,
        /// so departures do not synchronise into waves.
        /// </summary>
        internal static uint GetStayLength(ref Random random, uint averageStayFrames)
        {
            float multiplier = random.NextFloat(0.5f, 1.5f);
            float frames = averageStayFrames * multiplier;

            // Never shorter than a few hours, never longer than the guard below.
            float clamped = math.clamp(frames, kFramesPerDay / 4f, averageStayFrames * 2f);

            return (uint)math.max(1f, clamped);
        }
    }
}
