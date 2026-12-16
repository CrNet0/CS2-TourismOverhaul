using Game.Buildings;
using Game.Citizens;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// How many visitors an attraction holds and how many it has, from inside a job. One reading
    /// shared by AttractionCrowdingSystem (how appealing is it) and AttractionCapacitySystem (may
    /// anyone else go), so the two can never disagree about what full means.
    /// </summary>
    internal struct AttractionOccupancy
    {
        /// <summary>
        /// Fallback only. Visitors a lot cell holds, for an attraction the game gives no capacity:
        /// a 2x2 square holds 32, a 10x10 attraction 800.
        /// </summary>
        private const int kVisitorsPerLotCell = 8;

        public VisitLocationContext m_Visits;
        [ReadOnly] public BufferLookup<Renter> m_Renters;
        [ReadOnly] public ComponentLookup<Game.Buildings.LeisureProvider> m_LeisureProviders;
        [ReadOnly] public NativeHashMap<Entity, int> m_Sightseers;

        /// <param name="sightseers">
        /// VisitorRegistrationSystem.GetUnlistedSightseers. The job holding this has to depend on
        /// the handle that came with it and be handed back through AddSightseerReader.
        /// </param>
        public static AttractionOccupancy Create(SystemBase system, NativeHashMap<Entity, int> sightseers,
            float mixedBuildingCompanyRentPercentage)
        {
            return new AttractionOccupancy
            {
                m_Visits = new VisitLocationContext
                {
                    m_LocationVisitors = system.GetBufferLookup<LocationVisitor>(isReadOnly: true),
                    m_RideVisitors = system.GetBufferLookup<RideVisitors>(isReadOnly: true),
                    m_InstalledUpgrades = system.GetBufferLookup<InstalledUpgrade>(isReadOnly: true),
                    m_PropertyRenters = system.GetComponentLookup<PropertyRenter>(isReadOnly: true),
                    m_PrefabRefs = system.GetComponentLookup<PrefabRef>(isReadOnly: true),
                    m_VisitLocationDatas = system.GetComponentLookup<VisitLocationData>(isReadOnly: true),
                    m_AmusementRideDatas = system.GetComponentLookup<AmusementRideData>(isReadOnly: true),
                    m_VisitLocationPerCellDatas = system.GetComponentLookup<VisitLocationPerCellData>(isReadOnly: true),
                    m_BuildingPrefabDatas = system.GetComponentLookup<BuildingData>(isReadOnly: true),
                    m_BuildingPropertyDatas = system.GetComponentLookup<BuildingPropertyData>(isReadOnly: true),
                    m_MixedBuildingCompanyRentPercentage = mixedBuildingCompanyRentPercentage
                },
                m_Renters = system.GetBufferLookup<Renter>(isReadOnly: true),
                m_LeisureProviders = system.GetComponentLookup<Game.Buildings.LeisureProvider>(isReadOnly: true),
                m_Sightseers = sightseers
            };
        }

        /// <summary>The building keeps a visitor list (LocationVisitor).</summary>
        public bool HasVisitorList(Entity building) => m_Visits.m_LocationVisitors.HasBuffer(building);

        /// <returns>
        /// True when the figures are the game's own. False when the game gives the building no
        /// capacity and the lot-size estimate stands in: most landmarks carry only an Attraction
        /// component, and have no visitor list either.
        /// </returns>
        public bool Read(Entity building, Entity prefab, out int visitors, out int capacity)
        {
            // A commercial building's capacity belongs to the leisure company renting it, as in
            // the leisure search.
            Entity provider = building;
            Entity providerPrefab = prefab;
            if (LeisureUtils.TryGetRenterLeisureProvider(building, ref m_Renters, ref m_LeisureProviders,
                    ref m_Visits.m_PrefabRefs, out Entity renter, out Entity renterPrefab))
            {
                provider = renter;
                providerPrefab = renterPrefab;
            }

            if (LeisureUtils.TryGetProviderVisitors(provider, providerPrefab, ref m_Visits, out visitors, out capacity))
            {
                return true;
            }

            if (m_Visits.m_LocationVisitors.TryGetBuffer(building, out DynamicBuffer<LocationVisitor> listed))
            {
                visitors = LeisureUtils.CountPresent(building, listed, ref m_Visits.m_RideVisitors);
            }
            else if (!m_Sightseers.TryGetValue(building, out visitors))
            {
                visitors = 0;
            }

            int2 lot = m_Visits.m_BuildingPrefabDatas.TryGetComponent(prefab, out BuildingData data)
                ? data.m_LotSize
                : new int2(1, 1);
            capacity = math.max(1, lot.x * lot.y) * kVisitorsPerLotCell;
            return false;
        }
    }
}
