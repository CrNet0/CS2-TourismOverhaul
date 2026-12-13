using Game;
using Game.Economy;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Makes leisure venues affordable, by scaling what a visit costs, and gives them more service
    /// capacity.
    ///
    /// WHY
    ///
    /// Tourists skip the leisure cooldown (CitizenBehaviorSystem.DoLeisure), so a visitor is always
    /// willing to go out. Measured in a live city, non-lodging spending once ran at roughly 24,000
    /// per household per in-game day against a budget that allowed 1,050; wallets emptied in under
    /// a day and visitors were evicted as TouristNoMoney long before their stay was up. Leisure was
    /// about 71% of it.
    ///
    /// THE COST
    ///
    /// Game 1.7 charges a visit production per day / (visitor capacity x
    /// LeisureConfigData.m_BreakEvenOccupancy), spread over the day and rounded randomly
    /// (LeisureUtils.TryGetServiceUsePerDay). LeisureCostPercent scales m_BreakEvenOccupancy
    /// (ApplyVisitCost), which scales the charge directly and without a ceiling. The price surge
    /// term is no lever: it is clamped to [0.7, 1.3] and moves the wrong way as capacity rises.
    /// Up to 1.6 the setting scaled ServiceCompanyData.m_ServiceConsuming instead, which 1.7 no
    /// longer reads.
    ///
    /// THE CAPACITY
    ///
    /// m_MaxService is scaled by LeisureCapacityMultiplier because it raises the production
    /// ceiling and so keeps venues from stalling — the same reason HotelCapacitySystem scales it
    /// for hotels.
    ///
    /// SCOPE: leisure venues only, the companies whose prefab carries LeisureProviderData. Up to
    /// 2.0.1 the query took every prefab with ServiceCompanyData, which is every commercial
    /// company, so ordinary shops were rescaled too. It affects every customer at these venues,
    /// not only tourists: the price is a property of the venue, not the visitor. Lodging is
    /// excluded because HotelCapacitySystem owns it and would fight over the same field.
    ///
    /// PREFAB ENTITIES OUTLIVE A SAVE
    ///
    /// Prefab entities live for the whole game session, not one save. Up to 2.0.4 the authored
    /// figures were recorded afresh on every load, so a second load in a session recorded the
    /// already scaled values and scaled them again (a player measured m_MaxService at 20,000,
    /// 80,000, 320,000 across three loads, and land value beside every venue climbed with it).
    /// So the authored figure is kept for the session together with what this system last wrote:
    /// a live value equal to that is ours and the recorded original stands; anything else means the
    /// prefab was rebuilt or changed by someone else, and the live value is taken as the new
    /// original. Every write is authored x factor, so nothing compounds.
    ///
    /// Prefab data is never saved, so no save can carry a value scaled by an earlier version.
    /// That is why 2.2.0's restore of the authored m_ServiceConsuming is gone: it could only ever
    /// undo an earlier build in the same session, and the DLL cannot change mid-session.
    /// </summary>
    public partial class LeisurePricingSystem : GameSystemBase
    {
        private EntityQuery m_ServicePrefabQuery;

        private int m_AppliedMultiplier;
        private int m_AppliedCostPercent;

        /// <summary>
        /// Per venue prefab: authored m_MaxService (x), and the value this system last wrote over
        /// it (y).
        ///
        /// Kept outside the component so every write is base x factor rather than a
        /// read-modify-write, which is what stops repeated setting changes from compounding. Kept for
        /// the whole session, not per save, because the prefab entities are.
        /// </summary>
        private NativeHashMap<Entity, int2> m_Authored;

        /// <summary>Prefabs adjusted, for diagnostics.</summary>
        public int AdjustedVenues { get; private set; }

        // Prefab data, so this only needs to run when the setting changes.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Authored = new NativeHashMap<Entity, int2>(64, Allocator.Persistent);

            m_ServicePrefabQuery = GetEntityQuery(
                ComponentType.ReadWrite<Game.Companies.ServiceCompanyData>(),
                ComponentType.ReadOnly<IndustrialProcessData>(),
                ComponentType.ReadOnly<LeisureProviderData>(),
                ComponentType.ReadOnly<PrefabData>());

            m_CompanyQuery = GetEntityQuery(
                ComponentType.ReadWrite<Game.Companies.ServiceAvailable>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            m_LeisureConfigQuery = GetEntityQuery(ComponentType.ReadWrite<LeisureConfigData>());
        }

        private EntityQuery m_CompanyQuery;

        private EntityQuery m_LeisureConfigQuery;

        /// <summary>The game's own break-even occupancy, and the value this system last wrote.</summary>
        private float m_AuthoredBreakEven;
        private float m_WrittenBreakEven;

        protected override void OnDestroy()
        {
            if (m_Authored.IsCreated)
            {
                m_Authored.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Force a pass, so every venue prefab is checked against what was last written to it.
            // The recorded originals are kept: prefab entities outlive the save, and clearing them
            // here is what made each load in a session scale the already-scaled values again.
            m_AppliedMultiplier = 0;
            m_AppliedCostPercent = 0;

            // Now, before the simulation's first tick, not on the first update up to 4096 frames
            // later. In between, a venue's saved service stock, grown against the scaled maximum,
            // sat several times over the authored one: ServiceCompanySystem:169 flagged "not enough
            // customers" on every venue at once and the service price fell to its 0.7 floor, until
            // the update came round and it all went back as it was. Players saw it on every load.
            if (Mod.Settings != null && mode == GameMode.Game)
            {
                Apply(Mod.Settings);
                TrimServiceStock();
            }
        }

        /// <summary>
        /// Brings any commercial company's service stock at or over its prefab's maximum down to
        /// half of it, once per load. Stock above the maximum is unsold service that would take days to sell, and while
        /// it is there the company reads "not enough customers" and sells at the 0.7 price floor.
        ///
        /// Two ways it got there: up to 2.0.1 this system scaled every commercial company's
        /// capacity, not only leisure venues', so ordinary shops in older saves carry several times
        /// their maximum; and a venue's maximum drops back whenever the capacity setting is lowered.
        /// Hotels are left alone: HotelCapacitySystem sizes their maximum.
        /// </summary>
        private void TrimServiceStock()
        {
            if (m_CompanyQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            EntityManager.CompleteDependencyBeforeRW<Game.Companies.ServiceAvailable>();

            int trimmed = 0;
            int nearlyFull = 0;
            int checkedCompanies = 0;
            int ordinaryShops = 0;
            int fullOrdinaryShops = 0;
            NativeArray<Entity> companies = m_CompanyQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < companies.Length; i++)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(companies[i]).m_Prefab;

                    if (!EntityManager.HasComponent<Game.Companies.ServiceCompanyData>(prefab)
                        || (EntityManager.HasComponent<IndustrialProcessData>(prefab)
                            && (EntityManager.GetComponentData<IndustrialProcessData>(prefab).m_Output.m_Resource
                                & Resource.Lodging) != Resource.NoResource))
                    {
                        continue;
                    }

                    int max = EntityManager.GetComponentData<Game.Companies.ServiceCompanyData>(prefab).m_MaxService;
                    checkedCompanies++;
                    Game.Companies.ServiceAvailable stock =
                        EntityManager.GetComponentData<Game.Companies.ServiceAvailable>(companies[i]);

                    // Counted before any trim, for the log: how many ordinary shops sit on the
                    // game's own flag. It no longer starts ShopRecoverySystem (see there).
                    if (max > 0 && ShopRecoverySystem.IsOrdinaryShop(EntityManager, prefab))
                    {
                        ordinaryShops++;

                        if (stock.m_ServiceAvailable > max * 0.9f)
                        {
                            fullOrdinaryShops++;
                        }
                    }

                    // To half the maximum, not to the maximum: ServiceCompanySystem:169 flags a
                    // company once stock is above 90% of it (m_NoCustomersServiceLimit), so a trim
                    // to 100% left every trimmed company flagged. Half is well clear of that and
                    // puts the service price multiplier at its neutral 1.0. At or above the maximum
                    // only: vanilla stock can sit anywhere below it.
                    if (max > 0 && stock.m_ServiceAvailable >= max)
                    {
                        stock.m_ServiceAvailable = max / 2;
                        EntityManager.SetComponentData(companies[i], stock);
                        trimmed++;
                    }
                    else if (max > 0 && stock.m_ServiceAvailable > max * 0.9f)
                    {
                        // Over the game's own 90% flag, but within capacity: vanilla stock can sit
                        // there, so it is left alone and only counted.
                        nearlyFull++;
                    }
                }
            }
            finally
            {
                companies.Dispose();
            }

            Mod.Log.Info(
                $"Service stock on load, {checkedCompanies} commercial companies: {trimmed} at or over " +
                $"capacity trimmed to half; {nearlyFull} between 90% and 100% of capacity left as they are " +
                $"(the game flags those itself); {fullOrdinaryShops} of {ordinaryShops} ordinary shops over 90%.");
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null)
            {
                return;
            }

            Apply(settings);
        }

        private void Apply(TourismOverhaulSetting settings)
        {

            int multiplier = math.clamp(settings.LeisureCapacityMultiplier, 1, 10);
            int costPercent = math.clamp(settings.LeisureCostPercent, 5, 200);

            // Nothing to do unless one of the two factors has actually moved.
            if ((multiplier == m_AppliedMultiplier && costPercent == m_AppliedCostPercent)
                || m_ServicePrefabQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            int adjusted = 0;

            NativeArray<Entity> prefabs = m_ServicePrefabQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    Entity prefab = prefabs[i];

                    // Hotels are HotelCapacitySystem's business. Two systems scaling the same field
                    // would multiply each other's work.
                    if (EntityManager.GetComponentData<IndustrialProcessData>(prefab)
                            .m_Output.m_Resource == Resource.Lodging)
                    {
                        continue;
                    }

                    Game.Companies.ServiceCompanyData data =
                        EntityManager.GetComponentData<Game.Companies.ServiceCompanyData>(prefab);

                    if (data.m_MaxService <= 0)
                    {
                        continue;
                    }

                    // The recorded original stands only while the prefab still holds exactly what
                    // was last written to it. First sight of a prefab, or a value someone else put
                    // there, is taken as the authored state.
                    int authored = data.m_MaxService;
                    if (m_Authored.TryGetValue(prefab, out int2 record) && record.y == data.m_MaxService)
                    {
                        authored = record.x;
                    }

                    data.m_MaxService = (int)math.min((long)authored * multiplier, int.MaxValue);

                    EntityManager.SetComponentData(prefab, data);
                    m_Authored[prefab] = new int2(authored, data.m_MaxService);
                    adjusted++;
                }
            }
            finally
            {
                prefabs.Dispose();
            }

            bool costApplied = ApplyVisitCost(costPercent, out float breakEven);

            m_AppliedMultiplier = multiplier;
            m_AppliedCostPercent = costPercent;
            AdjustedVenues = adjusted;

            Mod.Log.Info(
                $"Leisure venues: service capacity x{multiplier} across {adjusted} prefab(s); visit cost " +
                (costApplied
                    ? $"{costPercent}% of the game's (break-even occupancy {m_AuthoredBreakEven:0.###} -> {breakEven:0.###})."
                    : "unchanged, no LeisureConfigData found."));
        }

        /// <summary>
        /// Scales what a visit costs. Since game 1.7, LeisureSystem charges each visit
        /// m_ServiceUse = production per day / (visitor capacity x m_BreakEvenOccupancy), spread
        /// over the citizen's updates in a day (LeisureUtils.TryGetServiceUsePerDay), so use and
        /// price per visit are inversely proportional to m_BreakEvenOccupancy. Dividing it by the
        /// cost factor scales every visit by exactly that factor. The value is read by nothing
        /// else, so this touches only the charge and the stock check in the leisure search that
        /// asks whether a venue can serve one more visit.
        ///
        /// Base x factor, like the venue fields: the authored value is held here and recognised
        /// by the value this system last wrote, so a reload never compounds it.
        /// </summary>
        private bool ApplyVisitCost(int costPercent, out float breakEven)
        {
            breakEven = 0f;

            if (m_LeisureConfigQuery.IsEmptyIgnoreFilter)
            {
                return false;
            }

            Entity config = m_LeisureConfigQuery.GetSingletonEntity();
            LeisureConfigData data = EntityManager.GetComponentData<LeisureConfigData>(config);

            // Ours only while it still holds exactly what was last written.
            if (!(m_AuthoredBreakEven > 0f && data.m_BreakEvenOccupancy == m_WrittenBreakEven))
            {
                m_AuthoredBreakEven = data.m_BreakEvenOccupancy;
            }

            if (m_AuthoredBreakEven <= 0f)
            {
                return false;
            }

            data.m_BreakEvenOccupancy = m_AuthoredBreakEven * 100f / costPercent;
            EntityManager.SetComponentData(config, data);
            m_WrittenBreakEven = data.m_BreakEvenOccupancy;
            breakEven = m_WrittenBreakEven;
            return true;
        }
    }
}
