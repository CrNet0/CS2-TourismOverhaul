using Game;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Makes old town buildings attractive in their own right.
    ///
    /// City attractiveness is the sum of AttractivenessProvider.m_Attractiveness over every building
    /// that carries one (TourismSystem:95-97), and in the base game that is essentially parks,
    /// attractions and signature landmarks. Ordinary zoned buildings contribute nothing, so a
    /// beautifully preserved old quarter draws no visitors at all unless a landmark happens to sit
    /// inside it. Tourism ends up bolted onto a handful of placed buildings rather than emerging
    /// from the character of a district.
    ///
    /// The game already lets the player mark a building as historical, which preserves its level.
    /// That is a statement about the building's character, and it is exactly the sort of place
    /// visitors go, so it should draw them. Every historical building is worth
    /// HistoricBuildingAttractiveness.
    ///
    /// Reading the player's own flag rather than inferring one from zone or asset names means it
    /// works for any building, in any zone, from any asset pack, and it puts the decision where the
    /// player already expects to make it. Mark a street of townhouses historical and the street
    /// becomes a destination; preserve an old quarter and it draws visitors the way a real one does.
    ///
    /// Small per building on purpose. A single old house should be worth very little; a whole
    /// quarter of them should be worth travelling for. The district earns it, not the building.
    ///
    /// WHO SETS THE VALUE
    ///
    /// Not this system. AttractionSystem rewrites every building's attractiveness every 256 frames
    /// from its prefab's AttractionData, which a zoned house does not have, so the value goes back
    /// to about 0 each cycle. Up to 2.2.1 this system re-applied the bonus through a 512-building
    /// cursor every 4,096 frames, which in a large city took days to come round: the bonus was
    /// almost never in effect. AttractionCrowdingSystem now applies max(native, bonus) right after
    /// every rewrite.
    ///
    /// This system only manages the component: it gives a historical building an
    /// AttractivenessProvider so AttractionSystem and the attractions search see it, and takes it
    /// away again from a building that is no longer historical, or when the setting is 0 — but
    /// only from a growable whose prefab has no Attraction of its own, which is the only kind the
    /// game lets the player mark (VisualCustomizeSection.CanBeHistorical) and the only kind that
    /// cannot carry the component natively. A building that has it natively never loses it. An
    /// earlier build removed it from every historic building at 0, signature buildings included.
    /// </summary>
    public partial class HistoricAttractivenessSystem : GameSystemBase
    {
        private EntityQuery m_BuildingQuery;
        private EndFrameBarrier m_EndFrameBarrier;

        // Rarely: buildings do not become historic on their own, and new ones appear slowly. The
        // walk is a Burst job over every building, so it no longer needs a cursor.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();

            m_BuildingQuery = GetEntityQuery(
                ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null || m_BuildingQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            Dependency = JobChunkExtensions.ScheduleParallel(new TagJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_BuildingType = GetComponentTypeHandle<Building>(isReadOnly: true),
                m_PrefabType = GetComponentTypeHandle<PrefabRef>(isReadOnly: true),
                m_ProviderType = GetComponentTypeHandle<AttractivenessProvider>(isReadOnly: true),
                m_AttractionDatas = GetComponentLookup<AttractionData>(isReadOnly: true),
                m_SpawnableDatas = GetComponentLookup<SpawnableBuildingData>(isReadOnly: true),
                m_PlaceableDatas = GetComponentLookup<PlaceableZonedBuildingData>(isReadOnly: true),
                m_Value = math.max(0, settings.HistoricBuildingAttractiveness),
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer().AsParallelWriter()
            }, m_BuildingQuery, Dependency);

            m_EndFrameBarrier.AddJobHandleForProducer(Dependency);
        }

        /// <summary>Adds the component to historic buildings, and removes it where this system added it.</summary>
        [BurstCompile]
        private struct TagJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<Building> m_BuildingType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public ComponentTypeHandle<AttractivenessProvider> m_ProviderType;
            [ReadOnly] public ComponentLookup<AttractionData> m_AttractionDatas;
            [ReadOnly] public ComponentLookup<SpawnableBuildingData> m_SpawnableDatas;
            [ReadOnly] public ComponentLookup<PlaceableZonedBuildingData> m_PlaceableDatas;
            public int m_Value;
            public EntityCommandBuffer.ParallelWriter m_CommandBuffer;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<Building> buildings = chunk.GetNativeArray(ref m_BuildingType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                bool provides = chunk.Has(ref m_ProviderType);

                for (int i = 0; i < entities.Length; i++)
                {
                    // Fully qualified: Game.Prefabs has its own BuildingFlags, with other values.
                    bool wanted = m_Value > 0
                        && (buildings[i].m_Flags & Game.Buildings.BuildingFlags.Historical) != 0;

                    if (wanted && !provides)
                    {
                        // The bonus straight away; AttractionCrowdingSystem keeps it there.
                        m_CommandBuffer.AddComponent(index, entities[i],
                            new AttractivenessProvider { m_Attractiveness = m_Value });
                    }
                    else if (!wanted && provides && IsOurs(prefabs[i].m_Prefab))
                    {
                        m_CommandBuffer.RemoveComponent<AttractivenessProvider>(index, entities[i]);
                    }
                }
            }

            /// <summary>
            /// A component this system must have added: the building is a growable the player can
            /// mark historical, and its prefab has no Attraction that would give it one
            /// (Attraction.GetArchetypeComponents requires m_Attractiveness above 0). Growables
            /// take no upgrades, so there is no upgrade's Attraction to consider.
            /// </summary>
            private bool IsOurs(Entity prefab) =>
                m_SpawnableDatas.HasComponent(prefab)
                && !m_PlaceableDatas.HasComponent(prefab)
                && !(m_AttractionDatas.TryGetComponent(prefab, out AttractionData attraction)
                     && attraction.m_Attractiveness > 0);
        }
    }
}
