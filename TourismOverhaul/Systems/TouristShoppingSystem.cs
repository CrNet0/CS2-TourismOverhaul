using Game;
using Game.Agents;
using Game.Citizens;
using Game.Common;
using Game.Economy;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Gives tourist households a reason to go shopping.
    ///
    /// Tourists loiter in parks because of how the behaviour decision is ordered.
    /// CitizenBehaviorSystem checks shopping before leisure (:759-774):
    ///
    ///     if (age is Adult or Elderly)
    ///     {
    ///         HouseholdNeed need = m_HouseholdNeeds[household];
    ///         if (need.m_Resource != Resource.NoResource && ...)
    ///         {
    ///             GoShopping(...);   // wins over leisure
    ///             continue;
    ///         }
    ///     }
    ///     if (!chunk.Has(ref m_LeisureType) && DoLeisure(...)) ...
    ///
    /// So a household with a need shops, and one without does leisure. Needs are produced by
    /// HouseholdBehaviorSystem from the household's own stock running down — it zeroes
    /// m_Resources, checks spendable money, then rolls for a resource (:260-314). A tourist
    /// household has no home, no stored goods and no consumption, so that path never generates
    /// anything and m_Resource stays NoResource for the whole visit.
    ///
    /// The result is a visitor who never once goes near a shop. Worse, it also means tourist
    /// spending never reaches commercial companies, so the tourism economy is largely fictional:
    /// visitors pay for lodging and nothing else.
    ///
    /// This fills that gap directly rather than trying to make the native path apply to tourists,
    /// which would require them to hold and consume goods they have nowhere to store. A tourist
    /// with money and no pending need periodically acquires one, and the native machinery takes it
    /// from there — GoShopping, ResourceBuyer, pathfinding, the till at the other end. Nothing
    /// about the purchase itself is reimplemented.
    ///
    /// The roll is a Burst job over the tourist households, scheduled behind the game's own
    /// writers of what it reads. Up to 2.2.1 it was a main-thread chunk walk that first waited for
    /// five of them to finish.
    /// </summary>
    public partial class TouristShoppingSystem : GameSystemBase
    {
        /// <summary>Below this, a tourist is saving for the hotel rather than browsing.</summary>
        private const int kMinimumShoppingMoney = 200;

        /// <summary>
        /// How much more keenly a cruise passenger shops than an ordinary visitor.
        ///
        /// They have a single day ashore instead of a week, and no room to go back to — the whole
        /// visit is the outing. Multiplying the player's setting rather than replacing it keeps the
        /// dial meaningful: turn tourist shopping down and cruise passengers ease off with everyone
        /// else.
        /// </summary>
        private const int kCruiseShoppingMultiplier = 3;

        /// <summary>
        /// Upper bound on a single shopping trip, in resource units.
        ///
        /// A sanity bound, not a balance lever: it stops one visitor clearing a shop's entire stock
        /// in a single visit. What a tourist actually buys is set by what they are carrying, which
        /// is the figure that should govern it.
        /// </summary>
        private const int kMaxShoppingAmount = 2000;

        private EntityQuery m_TouristQuery;
        private EndFrameBarrier m_EndFrameBarrier;

        /// <summary>The resources a visitor might buy. Built once: the resource list never changes.</summary>
        private NativeArray<Resource> m_Basket;

        // 262144 frames per in-game day. At 2048 this runs 128 times a day, so the per-update
        // chance below converts to a handful of shopping trips per visitor per day.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 2048;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            m_Basket = BuildShoppingBasket(Allocator.Persistent);

            m_TouristQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<Household>(),
                ComponentType.ReadWrite<HouseholdNeed>(),
                ComponentType.ReadOnly<Game.Economy.Resources>(),
                ComponentType.Exclude<MovingAway>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnDestroy()
        {
            // Read by the last job, which may still be running.
            CompleteDependency();

            if (m_Basket.IsCreated)
            {
                m_Basket.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null || settings.TouristShoppingChance <= 0
                || m_Basket.Length == 0 || m_TouristQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            Dependency = JobChunkExtensions.ScheduleParallel(new AssignNeedsJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_NeedType = GetComponentTypeHandle<HouseholdNeed>(),
                m_CruiseType = GetComponentTypeHandle<Components.CruisePassenger>(isReadOnly: true),
                m_ResourceType = GetBufferTypeHandle<Game.Economy.Resources>(isReadOnly: true),
                m_CitizenType = GetBufferTypeHandle<HouseholdCitizen>(isReadOnly: true),
                m_Basket = m_Basket,
                m_Chance = math.clamp(settings.TouristShoppingChance, 0, 100),
                m_Seed = math.max(1u, World.Time.ElapsedTime > 0
                    ? (uint)(World.Time.ElapsedTime * 1000d) * 747796405u + 2891336453u
                    : 1u),
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer().AsParallelWriter()
            }, m_TouristQuery, Dependency);

            m_EndFrameBarrier.AddJobHandleForProducer(Dependency);
        }

        /// <summary>
        /// The resources a visitor might plausibly buy.
        ///
        /// Commercial resources only, which is what EconomyUtils.IsCommercialResource already
        /// defines and what CommercialDemandSystem uses to decide what shops sell. Lodging is
        /// dropped because tourists acquire that through the hotel, not by shopping for it.
        /// </summary>
        private static NativeArray<Resource> BuildShoppingBasket(Allocator allocator)
        {
            NativeList<Resource> basket = new NativeList<Resource>(16, Allocator.Temp);

            ResourceIterator iterator = ResourceIterator.GetIterator();

            while (iterator.Next())
            {
                if (iterator.resource == Resource.Lodging || iterator.resource == Resource.NoResource)
                {
                    continue;
                }

                if (EconomyUtils.IsCommercialResource(iterator.resource))
                {
                    basket.Add(iterator.resource);
                }
            }

            NativeArray<Resource> result = basket.ToArray(allocator);
            basket.Dispose();

            return result;
        }

        [BurstCompile]
        private struct AssignNeedsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            public ComponentTypeHandle<HouseholdNeed> m_NeedType;
            [ReadOnly] public ComponentTypeHandle<Components.CruisePassenger> m_CruiseType;
            [ReadOnly] public BufferTypeHandle<Game.Economy.Resources> m_ResourceType;
            [ReadOnly] public BufferTypeHandle<HouseholdCitizen> m_CitizenType;
            [ReadOnly] public NativeArray<Resource> m_Basket;
            public int m_Chance;
            public uint m_Seed;
            public EntityCommandBuffer.ParallelWriter m_CommandBuffer;

            public void Execute(in ArchetypeChunk chunk, int index, bool useMask, in v128 mask)
            {
                // One stream per chunk, so the result does not depend on how chunks are split
                // between threads.
                Random random = Random.CreateFromIndex(m_Seed + (uint)index);

                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<HouseholdNeed> needs = chunk.GetNativeArray(ref m_NeedType);
                BufferAccessor<Game.Economy.Resources> resources = chunk.GetBufferAccessor(ref m_ResourceType);

                bool hasCitizens = chunk.Has(ref m_CitizenType);
                BufferAccessor<HouseholdCitizen> citizens =
                    hasCitizens ? chunk.GetBufferAccessor(ref m_CitizenType) : default;

                // Cruise passengers. Whole chunks of them, since they share an archetype, so
                // this is one test per chunk rather than per household.
                bool isCruise = chunk.Has(ref m_CruiseType);
                NativeArray<Components.CruisePassenger> cruisePassengers =
                    isCruise ? chunk.GetNativeArray(ref m_CruiseType) : default;

                // A cruise passenger has one day ashore and no hotel room to retreat to, so
                // they shop far more keenly than a visitor with a week and a bed. Raising the
                // chance rather than forcing it is what keeps the mix: a household that fails
                // the roll has no need, and CitizenBehaviorSystem then sends it to leisure
                // instead — so the same dial produces both shopping and sightseeing.
                int chunkChance = isCruise
                    ? math.min(100, m_Chance * kCruiseShoppingMultiplier)
                    : m_Chance;

                for (int i = 0; i < chunk.Count; i++)
                {
                    // Already shopping for something; leave it alone.
                    if (needs[i].m_Resource != Resource.NoResource)
                    {
                        continue;
                    }

                    // Recalled to the ship. Giving this household a reason to visit a shop now
                    // would send it away from the quay, because the need is checked before
                    // anything else — see ShorePartyJob.RecallToHarbour, which clears it for
                    // exactly this reason.
                    if (isCruise && cruisePassengers[i].m_Recalled != 0)
                    {
                        continue;
                    }

                    int occupants = hasCitizens ? citizens[i].Length : 0;

                    // A household with nobody in it cannot go anywhere.
                    if (occupants == 0)
                    {
                        continue;
                    }

                    int money = EconomyUtils.GetResources(Resource.Money, resources[i]);

                    if (money < kMinimumShoppingMoney)
                    {
                        continue;
                    }

                    if (random.NextInt(100) >= chunkChance)
                    {
                        continue;
                    }

                    // Spend a slice of what they are carrying, scaled by party size, so a
                    // family buys more than a lone traveller and nobody is asked to spend
                    // money they do not have.
                    //
                    // The ceiling used to be 200, which a visitor with a normal wallet exceeded
                    // eight times over — so it bound on essentially every trip and every
                    // shopper bought the same token amount. Raising the shopping chance then
                    // did nothing useful: more trips, each still capped at 200. Shops came to
                    // 1% of tourist spending against 94% for leisure, and the cap was most of
                    // the reason.
                    //
                    // The remaining ceiling is a sanity bound rather than a balance figure: it
                    // stops a single trip clearing out a company's entire stock.
                    int amount = math.clamp(money / 20 * occupants, 5, kMaxShoppingAmount);

                    needs[i] = new HouseholdNeed
                    {
                        m_Resource = m_Basket[random.NextInt(m_Basket.Length)],
                        m_Amount = amount
                    };

                    // Tell the ledger this household is going shopping. Catching ResourceBuyer
                    // later is unreliable — it exists only while a purchase is outstanding, and
                    // sampling misses most of them.
                    m_CommandBuffer.AddComponent<Components.ExpectsPurchase>(index, entities[i]);
                }
            }
        }
    }
}
