using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Simulation;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Puts a floor under the "lack of resources" efficiency penalty for hotels.
    ///
    /// ProcessingCompanySystem treats an empty larder as all or nothing (:205):
    ///
    ///     BuildingUtils.SetEfficiencyFactor(bufferData, EfficiencyFactor.LackResources,
    ///                                       (!flag4) ? 1 : 0);
    ///
    /// A zero multiplier drops the building to 0% efficiency, so a hotel that runs out of food
    /// stops serving guests entirely, earns nothing, and folds — while still paying its staff. It
    /// cannot trade its way back out, because it needs income to buy the supplies that would
    /// restore it. A hotel with no food in the kitchen ought to be a hotel with unhappy guests, not
    /// a hotel that ceases to exist.
    ///
    /// This raises that one factor to a configurable floor for lodging companies only, leaving
    /// every other efficiency factor and every other kind of business untouched. The value is
    /// rewritten each pass because ProcessingCompanySystem resets it whenever it runs.
    /// </summary>
    public partial class HotelEfficiencyFloorSystem : GameSystemBase
    {
        private SimulationSystem m_SimulationSystem;
        private EntityQuery m_HotelQuery;

        // Applying the floor writes each hotel's Efficiency buffer, and a write has to wait for every
        // job still reading or writing that buffer, which on the main thread was 6-10 ms per update
        // against almost no work. The same pass runs as a Burst job scheduled after them, still
        // straight after ProcessingCompanySystem's job that writes the zero, and ahead of any later
        // reader, which the job system orders behind it.
        private EntityStorageInfoLookup m_Entities;
        private SharedComponentTypeHandle<UpdateFrame> m_UpdateFrameType;
        private ComponentTypeHandle<PropertyRenter> m_PropertyRenterType;
        private BufferLookup<Efficiency> m_EfficiencyBuffers;

        /// <summary>
        /// Matches ProcessingCompanySystem exactly: 262144 / (kCompanyUpdatesPerDay * 16), which is
        /// 262144 / (256 * 16) = 64 frames.
        ///
        /// This has to be the same interval, not merely a frequent one. Running every 128 frames
        /// corrected only every second write, so the factor sat at 0 half the time and the panel
        /// flickered between -100% and -50%. Registered with UpdateAfter so the correction lands in
        /// the same frame the zero is written, rather than a frame later.
        /// </summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 64;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Entities = GetEntityStorageInfoLookup();
            m_UpdateFrameType = GetSharedComponentTypeHandle<UpdateFrame>();
            m_PropertyRenterType = GetComponentTypeHandle<PropertyRenter>(isReadOnly: true);
            // Read-write: the floor is applied by writing into this buffer (BuildingUtils.SetEfficiencyFactor).
            m_EfficiencyBuffers = GetBufferLookup<Efficiency>(isReadOnly: false);
            m_HotelQuery = GetEntityQuery(
                ComponentType.ReadOnly<LodgingProvider>(),
                ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<UpdateFrame>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null || !settings.EnableHotelEfficiencyFloor || m_HotelQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            m_Entities.Update(this);
            m_UpdateFrameType.Update(this);
            m_PropertyRenterType.Update(this);
            m_EfficiencyBuffers.Update(this);

            // Only the slot ProcessingCompanySystem has just processed. Each pass it writes the
            // factor for one sixteenth of companies, the chunks whose UpdateFrame matches this same
            // calculation (ProcessingCompanySystem:553, skipping the rest at :122), and nothing else
            // in the game writes LackResources. This system runs straight after it in the same
            // frame, so the frame index, and with it the slot, is the one it used. Every other hotel
            // still holds the floor written when its own slot last came round.
            uint updateFrame = SimulationUtils.GetUpdateFrame(
                m_SimulationSystem.frameIndex, EconomyUtils.kCompanyUpdatesPerDay, 16);

            Dependency = new FloorJob
            {
                m_UpdateFrameIndex = updateFrame,
                // A setting of 50 means "worst case 50% efficiency", i.e. a -50% penalty rather than
                // the -100% the base game applies.
                m_Floor = math.clamp(settings.HotelEfficiencyFloor, 0, 100) / 100f,
                m_Entities = m_Entities,
                m_UpdateFrameType = m_UpdateFrameType,
                m_PropertyRenterType = m_PropertyRenterType,
                m_EfficiencyBuffers = m_EfficiencyBuffers,
            }.Schedule(m_HotelQuery, Dependency);
        }

        [BurstCompile]
        private struct FloorJob : IJobChunk
        {
            public uint m_UpdateFrameIndex;
            public float m_Floor;
            [ReadOnly] public EntityStorageInfoLookup m_Entities;
            [ReadOnly] public SharedComponentTypeHandle<UpdateFrame> m_UpdateFrameType;
            [ReadOnly] public ComponentTypeHandle<PropertyRenter> m_PropertyRenterType;
            public BufferLookup<Efficiency> m_EfficiencyBuffers;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (chunk.GetSharedComponent(m_UpdateFrameType).m_Index != m_UpdateFrameIndex)
                {
                    return;
                }

                NativeArray<PropertyRenter> renters = chunk.GetNativeArray(ref m_PropertyRenterType);

                for (int i = 0; i < chunk.Count; i++)
                {
                    Entity property = renters[i].m_Property;

                    if (property == Entity.Null
                        || !m_Entities.Exists(property)
                        || !m_EfficiencyBuffers.HasBuffer(property))
                    {
                        continue;
                    }

                    DynamicBuffer<Efficiency> efficiencies = m_EfficiencyBuffers[property];

                    for (int e = 0; e < efficiencies.Length; e++)
                    {
                        if (efficiencies[e].m_Factor != EfficiencyFactor.LackResources)
                        {
                            continue;
                        }

                        if (efficiencies[e].m_Efficiency < m_Floor)
                        {
                            BuildingUtils.SetEfficiencyFactor(
                                efficiencies, EfficiencyFactor.LackResources, m_Floor);
                        }

                        break;
                    }
                }
            }
        }
    }
}
