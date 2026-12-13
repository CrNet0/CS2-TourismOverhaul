using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.UI;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Publishes tourism figures this mod computes to the UI layer, so the frontend module can
    /// add them to the native Tourism info view panel.
    ///
    /// The native panel (Game.UI.InGame.TourismInfoviewUISystem) publishes its rows as
    /// ValueBindings in the "tourismInfo" group — attractiveness, tourismRate, averageHotelPrice,
    /// weatherEffect. Its React component only renders those four, so new rows need a frontend
    /// module regardless; this system makes sure the data is there for it to read.
    ///
    /// Bindings are published under a separate group so nothing collides with the native ones.
    ///
    /// Every figure here is already computed by another system, so this only copies values. It
    /// runs in the UIUpdate phase, and UpdateSystem.Update(phase) updates every system in that
    /// phase on every rendered frame without consulting GetUpdateInterval, so an interval override
    /// would do nothing. The figures are throttled with a <see cref="UIUpdateState"/> instead, the
    /// way the game's own info view systems do it, and skipped while no panel is listening.
    /// </summary>
    public partial class TourismPanelUISystem : UISystemBase
    {
        private const string kGroup = "tourismOverhaul";

        /// <summary>
        /// Simulation frames between refreshes of the figures. 262144 frames make an in-game day,
        /// so 512 keeps the panel current without copying the same values every frame.
        /// </summary>
        private const int kUpdateInterval = 512;

        private ValueBinding<int> m_CitizensAway;
        private ValueBinding<int> m_CurrentTourists;
        private ValueBinding<int> m_TargetTourists;
        private ValueBinding<int> m_HotelRoomsFree;
        private ValueBinding<int> m_HotelRoomsTotal;

        private ValueBinding<int> m_ArrivalsRoad;
        private ValueBinding<int> m_ArrivalsTrain;
        private ValueBinding<int> m_ArrivalsAir;
        private ValueBinding<int> m_ArrivalsShip;

        private ValueBinding<int> m_SpentLodging;
        private ValueBinding<int> m_SpentGoods;
        private ValueBinding<int> m_SpentFares;
        private ValueBinding<int> m_SpentLeisure;
        private ValueBinding<int> m_SpentOther;

        private TouristSpendingLedgerSystem m_LedgerSystem;

        /// <summary>
        /// Whether the Tourism Finance view is the one currently open.
        ///
        /// Published from C# because the frontend cannot reliably discover it. The panel component
        /// receives only [closeHint, focusKey, onClose] and reads the active view from a binding
        /// internally; reaching that binding through the module registry failed twice, first for
        /// the wrong call signature and then with "activeInfoview is not defined". ToolSystem knows
        /// the answer directly, so ask it rather than continuing to guess at the UI plumbing.
        ///
        /// Refreshed every frame rather than on the figures' cadence: it decides whether the
        /// finance panel shows at all, the simulation frame does not advance while paused, and
        /// the check itself is a single comparison.
        /// </summary>
        private ValueBinding<bool> m_FinanceViewActive;

        private Game.Tools.ToolSystem m_ToolSystem;

        private ResidentTravelSystem m_ResidentTravelSystem;
        private TouristDemandSystem m_DemandSystem;

        private UIUpdateState m_UpdateState;

        /// <summary>
        /// Whether a panel was listening on the previous frame, so the figures are refreshed the
        /// moment one opens rather than up to <see cref="kUpdateInterval"/> frames later.
        /// </summary>
        private bool m_WasActive;

        /// <summary>In-game only, as the native info view systems are (InfoviewUISystemBase).</summary>
        public override GameMode gameMode => GameMode.Game;

        /// <summary>
        /// Whether any panel is subscribed to the figures. Only the Tourism panel and the Tourism
        /// Finance panel read them, so with both closed there is nothing to publish;
        /// TourismInfoviewUISystem gates on its own bindings the same way.
        /// </summary>
        private bool Active =>
            m_CitizensAway.active
            || m_CurrentTourists.active
            || m_TargetTourists.active
            || m_HotelRoomsFree.active
            || m_HotelRoomsTotal.active
            || m_ArrivalsRoad.active
            || m_ArrivalsTrain.active
            || m_ArrivalsAir.active
            || m_ArrivalsShip.active
            || m_SpentLodging.active
            || m_SpentGoods.active
            || m_SpentFares.active
            || m_SpentLeisure.active
            || m_SpentOther.active;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_ResidentTravelSystem = World.GetOrCreateSystemManaged<ResidentTravelSystem>();
            m_DemandSystem = World.GetOrCreateSystemManaged<TouristDemandSystem>();

            AddBinding(m_CitizensAway = new ValueBinding<int>(kGroup, "citizensAway", 0));
            AddBinding(m_CurrentTourists = new ValueBinding<int>(kGroup, "currentTourists", 0));
            AddBinding(m_TargetTourists = new ValueBinding<int>(kGroup, "targetTourists", 0));
            AddBinding(m_HotelRoomsFree = new ValueBinding<int>(kGroup, "hotelRoomsFree", 0));
            AddBinding(m_HotelRoomsTotal = new ValueBinding<int>(kGroup, "hotelRoomsTotal", 0));

            AddBinding(m_ArrivalsRoad = new ValueBinding<int>(kGroup, "arrivalsRoad", 0));
            AddBinding(m_ArrivalsTrain = new ValueBinding<int>(kGroup, "arrivalsTrain", 0));
            AddBinding(m_ArrivalsAir = new ValueBinding<int>(kGroup, "arrivalsAir", 0));
            AddBinding(m_ArrivalsShip = new ValueBinding<int>(kGroup, "arrivalsShip", 0));

            m_LedgerSystem = World.GetOrCreateSystemManaged<TouristSpendingLedgerSystem>();

            AddBinding(m_SpentLodging = new ValueBinding<int>(kGroup, "spentLodging", 0));
            AddBinding(m_SpentGoods = new ValueBinding<int>(kGroup, "spentGoods", 0));
            AddBinding(m_SpentFares = new ValueBinding<int>(kGroup, "spentFares", 0));
            AddBinding(m_SpentLeisure = new ValueBinding<int>(kGroup, "spentLeisure", 0));
            AddBinding(m_SpentOther = new ValueBinding<int>(kGroup, "spentOther", 0));

            m_ToolSystem = World.GetOrCreateSystemManaged<Game.Tools.ToolSystem>();
            AddBinding(m_FinanceViewActive = new ValueBinding<bool>(kGroup, "financeViewActive", false));

            m_UpdateState = UIUpdateState.Create(World, kUpdateInterval);
        }

        protected override void OnGameLoaded(Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);

            // A different city: publish its figures straight away rather than the last one's.
            m_UpdateState.ForceUpdate();
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();

            // Matched by name, which TourismFinanceViewSystem owns, rather than by the prefab object,
            // so this needs no reference to the view and cannot hold a stale one.
            m_FinanceViewActive.Update(
                m_ToolSystem != null
                && m_ToolSystem.activeInfoview != null
                && m_ToolSystem.activeInfoview.name == TourismFinanceViewSystem.kViewName);

            bool active = Active;

            if (active && !m_WasActive)
            {
                m_UpdateState.ForceUpdate();
            }

            m_WasActive = active;

            if (!active || !m_UpdateState.Advance())
            {
                return;
            }

            m_CitizensAway.Update(m_ResidentTravelSystem != null ? m_ResidentTravelSystem.CitizensAway : 0);
            m_CurrentTourists.Update(m_DemandSystem != null ? m_DemandSystem.CurrentTourists : 0);
            m_TargetTourists.Update(m_DemandSystem != null ? m_DemandSystem.TargetTourists : 0);

            // TouristDemandSystem's own room count, at most 256 frames old: total is free rooms plus
            // renters, so free is total less occupied. The same sums this system used to walk every
            // lodging chunk for, with two sync points, on every frame.
            int roomsTotal = m_DemandSystem != null ? m_DemandSystem.RoomsTotal : 0;
            int roomsOccupied = m_DemandSystem != null ? m_DemandSystem.RoomsOccupied : 0;
            m_HotelRoomsFree.Update(roomsTotal - roomsOccupied);
            m_HotelRoomsTotal.Update(roomsTotal);

            // (road, train, air, ship), in citizens, over the last full calendar month.
            Unity.Mathematics.int4 arrivals = m_DemandSystem != null
                ? m_DemandSystem.MonthlyArrivalsByMode
                : default;

            m_ArrivalsRoad.Update(arrivals.x);
            m_ArrivalsTrain.Update(arrivals.y);
            m_ArrivalsAir.Update(arrivals.z);
            m_ArrivalsShip.Update(arrivals.w);

            // Clamped into int for the binding: a month's spending in a large city fits easily,
            // and the panel formats it as money rather than showing raw precision.
            if (m_LedgerSystem != null)
            {
                m_SpentLodging.Update(Clamp(m_LedgerSystem.Lodging));
                m_SpentGoods.Update(Clamp(m_LedgerSystem.Goods));
                m_SpentFares.Update(Clamp(m_LedgerSystem.Fares));
                m_SpentLeisure.Update(Clamp(m_LedgerSystem.Leisure));
                m_SpentOther.Update(Clamp(m_LedgerSystem.Other));
            }
        }

        private static int Clamp(long value)
        {
            return value > int.MaxValue ? int.MaxValue : (int)value;
        }
    }
}
