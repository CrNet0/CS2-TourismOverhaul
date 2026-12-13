using Game;
using Game.Citizens;
using Game.Common;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Releases hotel rooms still held by households that no longer have anyone in them.
    ///
    /// THE LEAK
    ///
    /// A room is booked by appending the household to the hotel's Renter buffer, and the lodging
    /// update (LodgingProviderSystem, or HotelCapacitySystem's mirror of it) recomputes
    /// availability from that buffer on every pass:
    ///
    ///     provider.m_FreeRooms = roomCount - renters.Length;
    ///
    /// So a room frees itself the moment its renter leaves the buffer — and stays occupied forever
    /// if the renter never does. That is what has been happening. A tourist household loses its
    /// citizens when the visit ends but the household entity survives, keeping its place in the
    /// buffer and its room with it.
    ///
    /// Measured over a single snapshot: empty households rose by 3,253 while occupied rooms rose by
    /// 5,229, with the tourist population falling by 6,883 over the same period. Occupancy climbing
    /// while guests leave is the signature. Free rooms had collapsed to 475 of 35,163, which in turn
    /// drove a spike of TouristNoMoney departures as guests who could not move sat burning their
    /// budget.
    ///
    /// THE FIX
    ///
    /// Delete the husk households themselves, bounded so a large backlog is cleared gradually
    /// rather than in one spike, in a Burst job so the main thread neither does the work nor waits
    /// for it. Their rooms then come back on their own: the lodging update drops every renter that
    /// is no longer a TouristHousehold before it counts free rooms (LodgingProviderJob :117-123,
    /// and the same step in HotelCapacitySystem's mirror), and a deleted household no longer is
    /// one once it is destroyed.
    ///
    /// This used to walk every renter of every hotel first and drop the dead and empty ones
    /// itself. The dead ones the lodging update already drops, and the empty ones are exactly the
    /// husks deleted here, so that walk only repeated native work, over every guest in the city.
    ///
    /// A household is only considered a husk when it holds no citizens AND has no CurrentBuilding.
    /// That second condition matters: a freshly spawned household is briefly empty while it waits
    /// for HouseholdInitializeSystem, and it carries CurrentBuilding until it is initialised. Using
    /// both conditions means an arrival in flight can never be mistaken for a corpse.
    /// </summary>
    public partial class HotelRoomReclaimSystem : GameSystemBase
    {
        // Sized to outpace husk creation rather than merely keep up with it. At 512 and 256 the
        // release pass sat permanently at its ceiling while the backlog barely moved, which means
        // the cap, not the work, was the limit. This still bounds a frame's worth of work.

        /// <summary>Husk households deleted per update.</summary>
        private const int kMaxDeletionsPerUpdate = 1024;

        private EntityQuery m_HuskQuery;

        private EndFrameBarrier m_EndFrameBarrier;

        private BufferLookup<HouseholdCitizen> m_HouseholdCitizenBuffers;

        // 262144 frames per in-game day, so this runs 128 times a day. The cap above still clears
        // far more per day than any city generates.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 2048;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();

            m_HouseholdCitizenBuffers = GetBufferLookup<HouseholdCitizen>(isReadOnly: true);

            // Emptied tourist households. CurrentBuilding is excluded rather than tested, so an
            // arrival still waiting to be initialised is never in this query at all.
            m_HuskQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.Exclude<CurrentBuilding>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null || !settings.ReclaimAbandonedHotelRooms || m_HuskQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            m_HouseholdCitizenBuffers.Update(this);

            NativeList<Entity> households = m_HuskQuery.ToEntityListAsync(Allocator.TempJob, out JobHandle householdsReady);

            JobHandle job = new ReclaimJob
            {
                m_Households = households,
                m_HouseholdCitizens = m_HouseholdCitizenBuffers,
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
            }.Schedule(JobHandle.CombineDependencies(Dependency, householdsReady));

            households.Dispose(job);
            m_EndFrameBarrier.AddJobHandleForProducer(job);
            Dependency = job;
        }

        /// <summary>Deletes the emptied tourist households, with the cap it always had.</summary>
        [BurstCompile]
        private struct ReclaimJob : IJob
        {
            [ReadOnly] public NativeList<Entity> m_Households;
            [ReadOnly] public BufferLookup<HouseholdCitizen> m_HouseholdCitizens;
            public EntityCommandBuffer m_CommandBuffer;

            public void Execute()
            {
                int removed = 0;

                for (int i = 0; i < m_Households.Length && removed < kMaxDeletionsPerUpdate; i++)
                {
                    Entity household = m_Households[i];

                    if (!m_HouseholdCitizens.HasBuffer(household) || m_HouseholdCitizens[household].Length > 0)
                    {
                        continue;
                    }

                    m_CommandBuffer.AddComponent(household, default(Deleted));
                    removed++;
                }
            }
        }
    }
}
