using Game;
using Game.Citizens;
using Game.Common;
using Game.Economy;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Tracks where tourist money goes, split by what it was spent on.
    ///
    /// HOW THIS WORKS, AND WHY IT IS INFERRED
    ///
    /// Money leaves a tourist household through systems this mod does not own and cannot hook:
    /// LodgingProviderSystem charges for the room, ResourceBuyerSystem settles shopping,
    /// ResidentAISystem.GetTicketPrice takes transport fares, LeisureSystem spends at venues. None
    /// of them announces what it took or why.
    ///
    /// So this samples each household's wallet, and when the balance falls it attributes the drop to
    /// whatever that household was doing at the time:
    ///
    ///   holds a hotel and is not out shopping   -> lodging
    ///   a member carries ResourceBuyer          -> goods
    ///   a member is aboard a transport vehicle  -> fares
    ///   anything else                           -> leisure and other
    ///
    /// That is attribution, not accounting. A guest who shops on the way back from the museum has
    /// the whole drop counted as goods. The totals are exact — every coin that leaves a wallet is
    /// counted once — but the split between categories is a best reading of intent, and the panel
    /// says so.
    ///
    /// Wallets only ever fall, since tourists have no income, so a rise means arrivals rather than
    /// earnings and is ignored rather than counted as negative spending.
    ///
    /// PERSISTENCE
    ///
    /// The totals are saved with this system (IDefaultSerializable), not on an entity. Up to 2.0.4
    /// they lived on a singleton carrying <see cref="Components.TourismLedgerData"/>, and saving
    /// could die inside the game's writer with
    ///
    ///     NullReferenceException
    ///       at Colossal.Serialization.Entities.BinaryWriter.Write (System.UInt32 value)
    ///       at TourismOverhaul.Components.TourismLedgerData.Serialize[TWriter] (TWriter writer)
    ///       at ComponentDataSerializer`1+SerializeComponentDataJob`1[TourismLedgerData, BinaryWriter]
    ///       at (wrapper delegate-invoke) ...
    ///
    /// the same failure 1.8.3 removed from TouristArrivalBucket. A component's serializer runs as a
    /// job, and Burst cannot compile that job for a type from an assembly loaded at runtime, so for a
    /// mod type it runs on the managed fallback on a worker thread. A system's serializer is not a
    /// job at all: ComponentSystemSerializer calls Serialize on the main thread, inside the game's
    /// own save pass, so none of that machinery is involved.
    ///
    /// Saves from before the move still carry the old entity. It is read once on load, its figures
    /// taken if the save has none of the new kind, and destroyed, so it is never written again.
    /// </summary>
    public partial class TouristSpendingLedgerSystem : GameSystemBase, Colossal.Serialization.Entities.IDefaultSerializable
    {
        /// <summary>
        /// Layout version of the saved totals, written first. Add fields at the end, bump this, and
        /// read them conditionally.
        /// </summary>
        private const int kSaveVersion = 1;
        /// <summary>Households sampled per update. Bounds the cost in a large city.</summary>
        private const int kMaxPerUpdate = 1024;

        private EntityQuery m_TouristQuery;
        private EntityQuery m_LedgerQuery;
        private TouristDemandSystem m_DemandSystem;

        /// <summary>
        /// Last balance and the signals carried forward with it, per household. Entries for
        /// households that no longer exist are dropped once per sweep (SampleJob.ForgetDeparted).
        /// </summary>
        private NativeHashMap<Entity, int2> m_LastSample;

        private HotelCapacitySystem m_HotelSystem;
        private EndFrameBarrier m_EndFrameBarrier;

        private int m_Cursor;
        private int m_TrackedMonth = -1;

        // Spent this month, by category, in money.
        private long m_Lodging;
        private long m_Goods;
        private long m_Fares;
        private long m_Leisure;
        private long m_Other;

        // The last complete month, which is what the panel shows.
        private long m_LastLodging;
        private long m_LastGoods;
        private long m_LastFares;
        private long m_LastLeisure;
        private long m_LastOther;
        private bool m_HasCompleteMonth;

        /// <summary>
        /// Whether to report the last completed month or the one in progress.
        ///
        /// A settled month is the better figure, but only once there is one worth showing. A save
        /// made moments into a month banks almost nothing, and reporting that would leave the panel
        /// reading zero for a whole in-game day. So a banked month is used only if it actually
        /// contains something.
        /// </summary>
        private bool UseCompleteMonth =>
            m_HasCompleteMonth
            && (m_LastLodging + m_LastGoods + m_LastFares + m_LastLeisure + m_LastOther) > 0;

        /// <summary>Spent on hotel rooms over the last full month.</summary>
        public long Lodging => UseCompleteMonth ? m_LastLodging : m_Lodging;

        /// <summary>Spent in shops over the last full month.</summary>
        public long Goods => UseCompleteMonth ? m_LastGoods : m_Goods;

        /// <summary>Spent on transport fares over the last full month.</summary>
        public long Fares => UseCompleteMonth ? m_LastFares : m_Fares;

        /// <summary>Spent at leisure venues over the last full month.</summary>
        public long Leisure => UseCompleteMonth ? m_LastLeisure : m_Leisure;

        /// <summary>
        /// Spending that could not be attributed, over the last full month.
        ///
        /// Kept separate from leisure rather than folded into it, because the two say different
        /// things: leisure is a measurement, this is the residue. A large figure here means money is
        /// leaving tourist wallets by a path this system does not recognise, which is worth knowing
        /// rather than hiding inside a category that sounds like an answer.
        /// </summary>
        public long Other => UseCompleteMonth ? m_LastOther : m_Other;

        /// <summary>
        /// Times a household was seen mid-purchase, and times a ride was charged. For diagnostics.
        ///
        /// These separate "the signal never appears" from "the signal appears but no money follows".
        /// Shops reading zero could mean either, and the two need opposite fixes: the first would
        /// say ResourceBuyer is on an entity we are not looking at, the second that purchases settle
        /// outside the window we watch.
        /// </summary>
        public int GoodsSignalsSeen { get; private set; }

        /// <summary>Rides charged since load. For diagnostics.</summary>
        public int RidesCharged { get; private set; }

        // Frequent enough that a wallet rarely falls twice between samples, which would blur two
        // categories into one; rare enough not to matter.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 128;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Entities = GetEntityStorageInfoLookup();
            m_ExpectsPurchases = GetComponentLookup<Components.ExpectsPurchase>(isReadOnly: true);
            m_CurrentTransports = GetComponentLookup<Game.Citizens.CurrentTransport>(isReadOnly: true);
            m_CurrentVehicles = GetComponentLookup<Game.Creatures.CurrentVehicle>(isReadOnly: true);
            m_PublicTransports = GetComponentLookup<PublicTransport>(isReadOnly: true);
            m_CurrentRoutes = GetComponentLookup<Game.Routes.CurrentRoute>(isReadOnly: true);
            m_TransportLines = GetComponentLookup<Game.Routes.TransportLine>(isReadOnly: true);
            m_ResourceBuyers = GetComponentLookup<Game.Companies.ResourceBuyer>(isReadOnly: true);
            m_Leisures = GetComponentLookup<Game.Citizens.Leisure>(isReadOnly: true);
            m_ResourceBuffers = GetBufferLookup<Game.Economy.Resources>(isReadOnly: true);
            m_HouseholdCitizenBuffers = GetBufferLookup<HouseholdCitizen>(isReadOnly: true);
            m_DemandSystem = World.GetOrCreateSystemManaged<TouristDemandSystem>();
            m_HotelSystem = World.GetOrCreateSystemManaged<HotelCapacitySystem>();
            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();

            m_LastSample = new NativeHashMap<Entity, int2>(4096, Allocator.Persistent);
            m_Results = new NativeArray<long>((int)Result.Count, Allocator.Persistent);
            ResetResults();

            m_LedgerQuery = GetEntityQuery(ComponentType.ReadWrite<Components.TourismLedgerData>());

            m_TouristQuery = GetEntityQuery(
                ComponentType.ReadOnly<TouristHousehold>(),
                ComponentType.ReadOnly<Game.Economy.Resources>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Results.Dispose();

            if (m_LastSample.IsCreated)
            {
                m_LastSample.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Entities differ between sessions, so last session's balances mean nothing. The
            // totals, however, do — Deserialize or SetDefaults has already put them back. A sample
            // still in flight belongs to the old session and is dropped with them.
            m_LastJob.Complete();
            ResetResults();
            m_LastSample.Clear();
            m_Cursor = 0;

            // A new city starts its ledger from nothing, whatever the map file carried.
            if (purpose == Colossal.Serialization.Entities.Purpose.NewGame)
            {
                ClearTotals();
            }

            MigrateLegacyLedger();
        }

        /// <summary>
        /// Takes the figures from a save made before the totals moved onto this system, and removes
        /// the entity that held them so it is never serialized again. See the class summary for why
        /// it has to go rather than merely be ignored.
        /// </summary>
        private void MigrateLegacyLedger()
        {
            if (m_LedgerQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            if (!m_TotalsFromSave)
            {
                NativeArray<Components.TourismLedgerData> legacy =
                    m_LedgerQuery.ToComponentDataArray<Components.TourismLedgerData>(Allocator.Temp);
                try
                {
                    if (legacy.Length > 0)
                    {
                        Components.TourismLedgerData saved = legacy[0];

                        m_Lodging = saved.m_Lodging;
                        m_Goods = saved.m_Goods;
                        m_Fares = saved.m_Fares;
                        m_Leisure = saved.m_Leisure;
                        m_Other = saved.m_Other;

                        m_LastLodging = saved.m_LastLodging;
                        m_LastGoods = saved.m_LastGoods;
                        m_LastFares = saved.m_LastFares;
                        m_LastLeisure = saved.m_LastLeisure;
                        m_LastOther = saved.m_LastOther;

                        m_HasCompleteMonth = saved.m_HasCompleteMonth;
                        m_TrackedMonth = saved.m_Month;
                    }
                }
                finally
                {
                    legacy.Dispose();
                }
            }

            int removed = m_LedgerQuery.CalculateEntityCount();
            EntityManager.DestroyEntity(m_LedgerQuery);
            Mod.Log.Info($"Spending ledger moved off its saved entity ({removed} removed); it is now saved with its system.");
        }

        private void ClearTotals()
        {
            m_Lodging = m_Goods = m_Fares = m_Leisure = m_Other = 0;
            m_LastLodging = m_LastGoods = m_LastFares = m_LastLeisure = m_LastOther = 0;
            m_HasCompleteMonth = false;

            // -1, not 0, because 0 is a real month. RollOverMonthIfNeeded uses -1 to mean "nothing
            // has been counted yet" and skips banking on the first turnover. With 0 it treated the
            // very first update as a completed month, banked a set of zeros as the reported figure,
            // and the panel then showed nothing until the next month came round — an entire in-game
            // day later.
            m_TrackedMonth = -1;
        }

        /// <summary>Set when the save being loaded carried this system's totals.</summary>
        private bool m_TotalsFromSave;

        public void SetDefaults(Colossal.Serialization.Entities.Context context)
        {
            ClearTotals();
            m_TotalsFromSave = false;
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : Colossal.Serialization.Entities.IWriter
        {
            writer.Write(kSaveVersion);
            writer.Write(m_Lodging);
            writer.Write(m_Goods);
            writer.Write(m_Fares);
            writer.Write(m_Leisure);
            writer.Write(m_Other);
            writer.Write(m_LastLodging);
            writer.Write(m_LastGoods);
            writer.Write(m_LastFares);
            writer.Write(m_LastLeisure);
            writer.Write(m_LastOther);
            writer.Write(m_HasCompleteMonth);
            writer.Write(m_TrackedMonth);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : Colossal.Serialization.Entities.IReader
        {
            reader.Read(out int _);
            reader.Read(out m_Lodging);
            reader.Read(out m_Goods);
            reader.Read(out m_Fares);
            reader.Read(out m_Leisure);
            reader.Read(out m_Other);
            reader.Read(out m_LastLodging);
            reader.Read(out m_LastGoods);
            reader.Read(out m_LastFares);
            reader.Read(out m_LastLeisure);
            reader.Read(out m_LastOther);
            reader.Read(out m_HasCompleteMonth);
            reader.Read(out m_TrackedMonth);
            m_TotalsFromSave = true;
        }


        // Lookups for the sampling job. Sampling reads tourist wallets (Resources), which the game's
        // economy jobs write all through the frame, and on the main thread that meant waiting for
        // them: 10-12 ms per update against 1-1.6 ms of actual work. The job is scheduled after those
        // writers instead, so it reads exactly the same balances and the main thread waits for nothing.
        private EntityStorageInfoLookup m_Entities;
        private ComponentLookup<Components.ExpectsPurchase> m_ExpectsPurchases;
        private ComponentLookup<Game.Citizens.CurrentTransport> m_CurrentTransports;
        private ComponentLookup<Game.Creatures.CurrentVehicle> m_CurrentVehicles;
        private ComponentLookup<PublicTransport> m_PublicTransports;
        private ComponentLookup<Game.Routes.CurrentRoute> m_CurrentRoutes;
        private ComponentLookup<Game.Routes.TransportLine> m_TransportLines;
        private ComponentLookup<Game.Companies.ResourceBuyer> m_ResourceBuyers;
        private ComponentLookup<Game.Citizens.Leisure> m_Leisures;
        private BufferLookup<Game.Economy.Resources> m_ResourceBuffers;
        private BufferLookup<HouseholdCitizen> m_HouseholdCitizenBuffers;

        /// <summary>What the last job measured, folded into the totals on the next update. See <see cref="Result"/>.</summary>
        private NativeArray<long> m_Results;
        private JobHandle m_LastJob;

        private enum Result
        {
            Goods,
            Fares,
            Leisure,
            Other,
            GoodsSignals,
            Rides,
            Cursor,
            Count
        }

        protected override void OnUpdate()
        {
            // The last job was scheduled 128 frames ago; this only collects what it measured, into
            // the month it was measured in, before the calendar is checked.
            CollectLastSample();

            if (m_TouristQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            RollOverMonthIfNeeded();

            // Drain the exact lodging charges accumulated by the hotel system since last update.
            if (m_HotelSystem != null)
            {
                m_Lodging += m_HotelSystem.LodgingChargedSinceReset;
                m_HotelSystem.LodgingChargedSinceReset = 0;
            }

            m_Entities.Update(this);
            m_ExpectsPurchases.Update(this);
            m_CurrentTransports.Update(this);
            m_CurrentVehicles.Update(this);
            m_PublicTransports.Update(this);
            m_CurrentRoutes.Update(this);
            m_TransportLines.Update(this);
            m_ResourceBuyers.Update(this);
            m_Leisures.Update(this);
            m_ResourceBuffers.Update(this);
            m_HouseholdCitizenBuffers.Update(this);

            // Chunks, not entities.
            //
            // ToEntityArray allocated and filled an array of every tourist household — tens of
            // thousands — on every update, to then touch at most a thousand of them. The chunk
            // list is two orders of magnitude smaller, and entities are read straight out of the
            // chunks that are actually visited.
            NativeList<ArchetypeChunk> chunks =
                m_TouristQuery.ToArchetypeChunkListAsync(Allocator.TempJob, out JobHandle chunksReady);

            JobHandle job = new SampleJob
            {
                m_Chunks = chunks,
                m_EntityType = GetEntityTypeHandle(),
                m_Cursor = m_Cursor,
                m_Entities = m_Entities,
                m_ExpectsPurchases = m_ExpectsPurchases,
                m_CurrentTransports = m_CurrentTransports,
                m_CurrentVehicles = m_CurrentVehicles,
                m_PublicTransports = m_PublicTransports,
                m_CurrentRoutes = m_CurrentRoutes,
                m_TransportLines = m_TransportLines,
                m_ResourceBuyers = m_ResourceBuyers,
                m_Leisures = m_Leisures,
                m_ResourceBuffers = m_ResourceBuffers,
                m_HouseholdCitizens = m_HouseholdCitizenBuffers,
                m_LastSample = m_LastSample,
                m_CommandBuffer = m_EndFrameBarrier.CreateCommandBuffer(),
                m_Results = m_Results,
            }.Schedule(JobHandle.CombineDependencies(Dependency, chunksReady));

            chunks.Dispose(job);
            m_EndFrameBarrier.AddJobHandleForProducer(job);
            m_LastJob = job;
            Dependency = job;
        }

        /// <summary>Adds the last job's measurements to the running totals and takes its cursor.</summary>
        private void CollectLastSample()
        {
            m_LastJob.Complete();

            if (m_Results[(int)Result.Cursor] < 0)
            {
                return; // nothing scheduled since load
            }

            m_Goods += m_Results[(int)Result.Goods];
            m_Fares += m_Results[(int)Result.Fares];
            m_Leisure += m_Results[(int)Result.Leisure];
            m_Other += m_Results[(int)Result.Other];
            GoodsSignalsSeen += (int)m_Results[(int)Result.GoodsSignals];
            RidesCharged += (int)m_Results[(int)Result.Rides];
            m_Cursor = (int)m_Results[(int)Result.Cursor];

            ResetResults();
        }

        private void ResetResults()
        {
            for (int i = 0; i < m_Results.Length; i++)
            {
                m_Results[i] = 0;
            }

            m_Results[(int)Result.Cursor] = -1;
        }

        /// <summary>
        /// Banks the month when the calendar turns over, so the panel reports a settled figure
        /// rather than a total that climbs all month. Uses the same boundary as the arrival
        /// counters, so the two are comparable.
        /// </summary>
        private void RollOverMonthIfNeeded()
        {
            int month = m_DemandSystem != null ? m_DemandSystem.MonthIndex : -1;

            if (month == m_TrackedMonth)
            {
                return;
            }

            if (m_TrackedMonth != -1)
            {
                m_LastLodging = m_Lodging;
                m_LastGoods = m_Goods;
                m_LastFares = m_Fares;
                m_LastLeisure = m_Leisure;
                m_LastOther = m_Other;
                m_HasCompleteMonth = true;
            }

            m_Lodging = 0;
            m_Goods = 0;
            m_Fares = 0;
            m_Leisure = 0;
            m_Other = 0;
            m_TrackedMonth = month;
        }

        private const int kFlagGoods = 1;

        /// <summary>Set while a member is out at a venue, which is a positive leisure signal.</summary>
        private const int kFlagLeisure = 4;

        /// <summary>Set while a member is aboard, so a single ride is charged once.</summary>
        private const int kFlagAboard = 2;

        /// <summary>
        /// Samples up to <see cref="kMaxPerUpdate"/> wallets from the cursor on, and attributes each
        /// drop since the last sample. The same walk, in the same order, as the main-thread version.
        /// </summary>
        [BurstCompile]
        private struct SampleJob : IJob
        {
            [ReadOnly] public NativeList<ArchetypeChunk> m_Chunks;
            [ReadOnly] public EntityTypeHandle m_EntityType;
            public int m_Cursor;

            [ReadOnly] public EntityStorageInfoLookup m_Entities;
            [ReadOnly] public ComponentLookup<Components.ExpectsPurchase> m_ExpectsPurchases;
            [ReadOnly] public ComponentLookup<Game.Citizens.CurrentTransport> m_CurrentTransports;
            [ReadOnly] public ComponentLookup<Game.Creatures.CurrentVehicle> m_CurrentVehicles;
            [ReadOnly] public ComponentLookup<PublicTransport> m_PublicTransports;
            [ReadOnly] public ComponentLookup<Game.Routes.CurrentRoute> m_CurrentRoutes;
            [ReadOnly] public ComponentLookup<Game.Routes.TransportLine> m_TransportLines;
            [ReadOnly] public ComponentLookup<Game.Companies.ResourceBuyer> m_ResourceBuyers;
            [ReadOnly] public ComponentLookup<Game.Citizens.Leisure> m_Leisures;
            [ReadOnly] public BufferLookup<Game.Economy.Resources> m_ResourceBuffers;
            [ReadOnly] public BufferLookup<HouseholdCitizen> m_HouseholdCitizens;

            public NativeHashMap<Entity, int2> m_LastSample;
            public EntityCommandBuffer m_CommandBuffer;
            public NativeArray<long> m_Results;

            public void Execute()
            {
                int index = 0;
                int taken = 0;

                for (int c = 0; c < m_Chunks.Length && taken < kMaxPerUpdate; c++)
                {
                    ArchetypeChunk chunk = m_Chunks[c];

                    // Skip whole chunks that fall before the cursor without reading them.
                    if (index + chunk.Count <= m_Cursor)
                    {
                        index += chunk.Count;
                        continue;
                    }

                    NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);

                    int start = math.max(0, m_Cursor - index);

                    for (int i = start; i < entities.Length && taken < kMaxPerUpdate; i++)
                    {
                        Sample(entities[i]);
                        taken++;
                    }

                    index += chunk.Count;
                }

                // Wrap when the sweep reaches the end, so every household is visited in turn.
                bool wrapped = taken < kMaxPerUpdate;
                m_Results[(int)Result.Cursor] = wrapped ? 0 : m_Cursor + taken;

                if (wrapped)
                {
                    ForgetDeparted();
                }
            }

            /// <summary>
            /// Drops the samples of households that no longer exist, once per full sweep.
            ///
            /// Without this the map kept an entry for every tourist household seen since load, so it
            /// grew for the whole session. A destroyed entity can never be sampled again: if its
            /// index is reused the new entity has a different version, so a different key. Removing
            /// those entries therefore changes no figure, only the memory they held. Once per sweep
            /// is enough to keep the map at roughly the number of households alive.
            /// </summary>
            private void ForgetDeparted()
            {
                NativeArray<Entity> keys = m_LastSample.GetKeyArray(Allocator.Temp);

                for (int i = 0; i < keys.Length; i++)
                {
                    if (!m_Entities.Exists(keys[i]))
                    {
                        m_LastSample.Remove(keys[i]);
                    }
                }

                keys.Dispose();
            }

            private void Sample(Entity household)
            {
                if (!m_ResourceBuffers.HasBuffer(household))
                {
                    return;
                }

                int balance = EconomyUtils.GetResources(
                    Resource.Money,
                    m_ResourceBuffers[household]);

                if (!m_LastSample.TryGetValue(household, out int2 previous))
                {
                    // First sight. Record it; the next sample measures against this one.
                    m_LastSample[household] = new int2(balance, Observe(household));
                    return;
                }

                // Fares are counted exactly, on the transition onto a vehicle, and taken out of the
                // drop before anything else is attributed so they are not counted twice.
                int fare = FareForNewBoarding(household, previous.y, out int aboardFlag);

                if (fare > 0)
                {
                    m_Results[(int)Result.Fares] += fare;
                    m_Results[(int)Result.Rides]++;
                }

                int observed = Observe(household);

                if ((observed & kFlagGoods) != 0)
                {
                    m_Results[(int)Result.GoodsSignals]++;
                }

                int seen = observed | aboardFlag;

                int spent = previous.x - balance - fare;

                // Signals carried forward from earlier samples, plus whatever is visible now.
                //
                // This is the part that makes shops and fares measurable at all. Both states are
                // momentary — a citizen carries ResourceBuyer only while a purchase is outstanding,
                // and rides a vehicle only for the journey — so requiring the signal to be visible at
                // the instant the money moves almost never worked, and the spending fell to "other".
                // Remembering that a household was shopping until its next drop is what connects the
                // two, since a wallet that falls after we saw someone buying almost certainly fell
                // because of it.
                int flags = previous.y | seen;

                // Wallets only fall. A rise means a recycled entity, not income.
                if (spent <= 0)
                {
                    m_LastSample[household] = new int2(balance, flags);
                    return;
                }

                // Lodging is not inferred here at all — HotelCapacitySystem counts it exactly, where
                // guests are billed. What is measured here is the rest: the wallet fell by more than
                // the room can explain, so something else was bought.
                if ((flags & kFlagGoods) != 0)
                {
                    m_Results[(int)Result.Goods] += spent;

                    // The trip has been paid for, so the mark has done its job.
                    if (m_ExpectsPurchases.HasComponent(household))
                    {
                        m_CommandBuffer.RemoveComponent<Components.ExpectsPurchase>(household);
                    }
                }
                else if ((flags & kFlagLeisure) != 0)
                {
                    m_Results[(int)Result.Leisure] += spent;
                }
                else
                {
                    m_Results[(int)Result.Other] += spent;
                }

                // Shopping and leisure signals are consumed by the drop they explain. The aboard flag
                // is kept, since it tracks a ride in progress rather than an unexplained payment.
                m_LastSample[household] = new int2(balance, flags & kFlagAboard);
            }

            /// <summary>
            /// The fare a household owes for any ride it has just started, and whether it is riding.
            ///
            /// Fares cannot be observed the way lodging can, because the game charges them inside
            /// ResidentAISystem's boarding queue (:3922-3928) — one instant, no lingering state, and
            /// the money goes straight to the city budget rather than to a company, so residents' and
            /// visitors' fares are indistinguishable at the point of payment.
            ///
            /// They can be reconstructed, though. The price is a property of the route
            /// (ResidentAISystem.GetTicketPrice:3046-3057 reads CurrentRoute on the vehicle and then
            /// TransportLine.m_TicketPrice), so seeing a tourist newly aboard a vehicle is enough to
            /// know what they just paid. Counting on the transition from not-aboard to aboard charges
            /// each ride exactly once, and only for tourist households — which is precisely the split
            /// the city budget cannot give us.
            /// </summary>
            private int FareForNewBoarding(Entity household, int previousFlags, out int aboardFlag)
            {
                aboardFlag = 0;

                if (!m_HouseholdCitizens.HasBuffer(household))
                {
                    return 0;
                }

                DynamicBuffer<HouseholdCitizen> citizens = m_HouseholdCitizens[household];

                int fare = 0;

                for (int i = 0; i < citizens.Length; i++)
                {
                    Entity vehicle = PublicVehicleOf(citizens[i].m_Citizen);

                    if (vehicle == Entity.Null)
                    {
                        continue;
                    }

                    aboardFlag = kFlagAboard;

                    // Already counted when this ride began.
                    if ((previousFlags & kFlagAboard) != 0)
                    {
                        continue;
                    }

                    fare += TicketPrice(vehicle);
                }

                return fare;
            }

            /// <summary>
            /// The vehicle a citizen is riding, if it is one they had to pay for.
            ///
            /// A Citizen is a record, not a body. The thing that physically moves is a separate
            /// creature entity, and CurrentVehicle lives on that — which is why looking for it on the
            /// citizen found nothing and fares read zero. CurrentTransport is the link between the two
            /// (the same hop CommonPathfindSetup:88-95 makes when resolving where someone is).
            /// </summary>
            private Entity PublicVehicleOf(Entity citizen)
            {
                Entity traveller = citizen;

                if (m_CurrentTransports.HasComponent(citizen))
                {
                    Entity transport = m_CurrentTransports[citizen].m_CurrentTransport;

                    if (transport != Entity.Null && m_Entities.Exists(transport))
                    {
                        traveller = transport;
                    }
                }

                if (!m_CurrentVehicles.HasComponent(traveller))
                {
                    return Entity.Null;
                }

                Entity vehicle = m_CurrentVehicles[traveller].m_Vehicle;

                if (vehicle == Entity.Null || !m_Entities.Exists(vehicle))
                {
                    return Entity.Null;
                }

                // Their own car carries no PublicTransport, which is the distinction that matters:
                // driving is free, riding is not.
                return m_PublicTransports.HasComponent(vehicle) ? vehicle : Entity.Null;
            }

            /// <summary>Mirrors ResidentAISystem.GetTicketPrice (:3046-3057).</summary>
            private int TicketPrice(Entity vehicle)
            {
                if (!m_CurrentRoutes.HasComponent(vehicle))
                {
                    return 0;
                }

                Entity route = m_CurrentRoutes[vehicle].m_Route;

                if (route == Entity.Null || !m_TransportLines.HasComponent(route))
                {
                    return 0;
                }

                return m_TransportLines[route].m_TicketPrice;
            }

            /// <summary>
            /// What the household appears to be doing, as flags.
            ///
            /// Both signals are positive rather than inferred: a citizen carrying ResourceBuyer is
            /// definitely buying something, and one aboard a vehicle marked PublicTransport is
            /// definitely paying to ride it. Their own car is not, which is the distinction that
            /// matters — driving is free, riding is not.
            ///
            /// Stops at the first citizen that shows either signal, since one is enough to explain the
            /// household's next drop and the buffers are walked for every sampled household.
            /// </summary>
            private int Observe(Entity household)
            {
                if (!m_HouseholdCitizens.HasBuffer(household))
                {
                    return 0;
                }

                DynamicBuffer<HouseholdCitizen> citizens = m_HouseholdCitizens[household];

                // Set by TouristShoppingSystem when it sends the household shopping, and cleared by
                // the drop that pays for it. Far more reliable than catching ResourceBuyer, which
                // exists only while a purchase is outstanding and is usually gone by the time we look.
                if (m_ExpectsPurchases.HasComponent(household))
                {
                    return kFlagGoods;
                }

                int leisure = 0;

                for (int i = 0; i < citizens.Length; i++)
                {
                    Entity citizen = citizens[i].m_Citizen;

                    if (m_ResourceBuyers.HasComponent(citizen))
                    {
                        return kFlagGoods;
                    }

                    // Leisure is a weaker signal than a purchase, so it does not return early — a
                    // household with one member shopping and another at a venue should count as
                    // shopping, since that is the more specific claim.
                    if (m_Leisures.HasComponent(citizen))
                    {
                        leisure = kFlagLeisure;
                    }
                }

                return leisure;
            }
        }
    }
}
