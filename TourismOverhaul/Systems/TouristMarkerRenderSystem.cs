using Game;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Rendering;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Draws a coloured ring on the ground under every tourist, and optionally under the vehicle
    /// each one is riding. Off by default (HighlightTourists).
    ///
    /// Entity chain, traced from the game:
    ///     TouristHousehold -> HouseholdCitizen -> Citizen
    ///     Citizen.CurrentTransport.m_CurrentTransport -> Resident creature
    ///         (ObjectEmergeSystem.cs:341, TripNeededSystem.cs:1615)
    ///     Resident.CurrentVehicle.m_Vehicle -> the vehicle it is riding, when aboard one
    ///
    /// The chain is walked by one Burst job each frame, which reads the positions and writes the
    /// rings straight into OverlayRenderSystem's buffer. It used to take two systems: one walked
    /// the chain on the main thread through EntityManager every 128 frames and added or removed a
    /// TouristOutline tag, a structural change, on every entity that gained or lost the mark; this
    /// one then read Transform from the tagged chunks on the main thread without waiting for the
    /// jobs that write it. The job is scheduled after those writers instead, and changes nothing.
    /// Cost is driven by the number of tourist households, and is only paid while the setting is on.
    ///
    /// Why not the native outline: Game.Tools.Highlighted does produce an outline, but its colour
    /// is not per-entity. BatchDataSystem.cs:768 resolves the _Outlines_Color shader property from
    /// the five global colours in RenderingSettingsData —
    ///     Error -> m_ErrorColor, Warning -> m_WarningColor, Override -> m_OverrideColor,
    ///     otherwise -> m_HoveredColor
    /// so a plain Highlighted always paints the hover colour, and changing it would recolour hover
    /// for the entire game.
    ///
    /// OverlayRenderSystem.Buffer.DrawCircle takes an arbitrary colour per call
    /// (OverlayRenderSystem.cs:127), which is how tools and info views draw. That gives a fully
    /// configurable colour and a look that is clearly distinct from a hover highlight.
    ///
    /// Registered with UpdateBefore&lt;_, OverlayRenderSystem&gt; so the buffer is filled before it
    /// is consumed.
    /// </summary>
    public partial class TouristMarkerRenderSystem : GameSystemBase
    {
        private EntityQuery m_TouristHouseholdQuery;
        private OverlayRenderSystem m_OverlayRenderSystem;

        private ComponentLookup<CurrentTransport> m_CurrentTransports;
        private ComponentLookup<CurrentVehicle> m_CurrentVehicles;
        private ComponentLookup<Game.Objects.Transform> m_Transforms;
        private ComponentLookup<Deleted> m_Deleted;
        private ComponentLookup<Temp> m_Temp;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_OverlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();

            m_TouristHouseholdQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<HouseholdCitizen>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_CurrentTransports = GetComponentLookup<CurrentTransport>(isReadOnly: true);
            m_CurrentVehicles = GetComponentLookup<CurrentVehicle>(isReadOnly: true);
            m_Transforms = GetComponentLookup<Game.Objects.Transform>(isReadOnly: true);
            m_Deleted = GetComponentLookup<Deleted>(isReadOnly: true);
            m_Temp = GetComponentLookup<Temp>(isReadOnly: true);

            RequireForUpdate(m_TouristHouseholdQuery);
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;
            if (settings == null || !settings.HighlightTourists)
            {
                return;
            }

            Color outlineColor = settings.GetMarkerColor();
            Color fillColor = outlineColor;
            fillColor.a *= 0.25f;

            float diameter = math.max(0.5f, settings.MarkerSize);
            float outlineWidth = math.max(0.05f, diameter * 0.12f);

            m_CurrentTransports.Update(this);
            m_CurrentVehicles.Update(this);
            m_Transforms.Update(this);
            m_Deleted.Update(this);
            m_Temp.Update(this);

            OverlayRenderSystem.Buffer buffer = m_OverlayRenderSystem.GetBuffer(out JobHandle bufferDeps);

            NativeParallelHashSet<Entity> drawn = new NativeParallelHashSet<Entity>(1024, Allocator.TempJob);

            // Scheduled, not parallel: the overlay buffer and the set are single-writer.
            JobHandle job = new DrawMarkersJob
            {
                m_CitizenType = GetBufferTypeHandle<HouseholdCitizen>(isReadOnly: true),
                m_CurrentTransports = m_CurrentTransports,
                m_CurrentVehicles = m_CurrentVehicles,
                m_Transforms = m_Transforms,
                m_Deleted = m_Deleted,
                m_Temp = m_Temp,
                m_Drawn = drawn,
                m_Buffer = buffer,
                m_IncludeVehicles = settings.HighlightTouristVehicles,
                m_OutlineColor = outlineColor,
                m_FillColor = fillColor,
                m_OutlineWidth = outlineWidth,
                m_Diameter = diameter,
            }.Schedule(m_TouristHouseholdQuery, JobHandle.CombineDependencies(Dependency, bufferDeps));

            drawn.Dispose(job);
            m_OverlayRenderSystem.AddBufferWriter(job);
            Dependency = job;
        }

        /// <summary>
        /// Rings each tourist's creature, and the vehicle it is riding when that is enabled.
        ///
        /// Each entity is drawn once however many tourists lead to it, a bus full of them included,
        /// since overlapping translucent rings would read darker than a single one.
        /// </summary>
        [BurstCompile]
        private struct DrawMarkersJob : IJobChunk
        {
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            [ReadOnly] public ComponentLookup<CurrentTransport> m_CurrentTransports;
            [ReadOnly] public ComponentLookup<CurrentVehicle> m_CurrentVehicles;
            [ReadOnly] public ComponentLookup<Game.Objects.Transform> m_Transforms;
            [ReadOnly] public ComponentLookup<Deleted> m_Deleted;
            [ReadOnly] public ComponentLookup<Temp> m_Temp;

            public NativeParallelHashSet<Entity> m_Drawn;
            public OverlayRenderSystem.Buffer m_Buffer;

            public bool m_IncludeVehicles;
            public Color m_OutlineColor;
            public Color m_FillColor;
            public float m_OutlineWidth;
            public float m_Diameter;

            public void Execute(
                in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                BufferAccessor<HouseholdCitizen> households = chunk.GetBufferAccessor(ref m_CitizenType);

                for (int i = 0; i < households.Length; i++)
                {
                    DynamicBuffer<HouseholdCitizen> citizens = households[i];

                    for (int j = 0; j < citizens.Length; j++)
                    {
                        if (!m_CurrentTransports.TryGetComponent(citizens[j].m_Citizen, out CurrentTransport transport))
                        {
                            continue;
                        }

                        Entity creature = transport.m_CurrentTransport;

                        if (creature == Entity.Null)
                        {
                            continue;
                        }

                        Draw(creature);

                        if (m_IncludeVehicles
                            && m_CurrentVehicles.TryGetComponent(creature, out CurrentVehicle vehicle)
                            && vehicle.m_Vehicle != Entity.Null)
                        {
                            Draw(vehicle.m_Vehicle);
                        }
                    }
                }
            }

            /// <summary>
            /// Rings one entity, once per frame, if it exists, has a position and is neither being
            /// deleted nor a tool preview: the same entities the tag query used to match.
            /// </summary>
            private void Draw(Entity entity)
            {
                if (!m_Drawn.Add(entity)
                    || !m_Transforms.TryGetComponent(entity, out Game.Objects.Transform transform)
                    || m_Deleted.HasComponent(entity)
                    || m_Temp.HasComponent(entity))
                {
                    return;
                }

                m_Buffer.DrawCircle(
                    m_OutlineColor,
                    m_FillColor,
                    m_OutlineWidth,
                    OverlayRenderSystem.StyleFlags.Projected,
                    new float2(0f, 1f),
                    transform.m_Position,
                    m_Diameter);
            }
        }
    }
}
