using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace TourismOverhaul
{
    /// <summary>
    /// Mod settings.
    ///
    /// Only choices a player would reasonably want to make are shown. Everything else — the bug
    /// fixes, and the pacing and throttling values that were tuned during development — is marked
    /// [SettingsUIHidden] and left at a fixed value. Hidden entries still live in the settings file,
    /// so they can be edited by hand if someone really needs to, but they do not clutter the panel.
    ///
    /// The bug fixes in particular are hidden deliberately: turning off "discard 80% of arrivals"
    /// is not a preference, it is just a broken game.
    /// </summary>
    [FileLocation("ModsSettings/TourismOverhaul/TourismOverhaul")]
    [SettingsUIGroupOrder(GroupDemand, GroupRouting, GroupHotels, GroupStay, GroupOutbound, GroupDisplay, GroupReporting)]
    [SettingsUIShowGroupName(GroupDemand, GroupRouting, GroupHotels, GroupStay, GroupOutbound, GroupDisplay, GroupReporting)]
    public sealed class TourismOverhaulSetting : ModSetting
    {
        public const string SectionMain = "Main";

        public const string GroupRouting = "Arrivals";
        public const string GroupDemand = "Demand";
        public const string GroupStay = "LengthOfStay";
        public const string GroupReporting = "Reporting";
        public const string GroupDisplay = "Display";
        public const string GroupHotels = "Hotels";
        public const string GroupOutbound = "Outbound";
        public const string GroupBudget = "Budget";

        public TourismOverhaulSetting(IMod mod) : base(mod)
        {
        }

        // ================================================================ shown

        // ---- How much tourism ----

        /// <summary>Tourists supported per 1000 citizens at full attractiveness.</summary>
        [SettingsUISlider(min = 0f, max = 200f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int TouristsPerThousandCitizens { get; set; } = 60;

        /// <summary>
        /// Attractiveness of each building the player has marked historic.
        ///
        /// The base game gives ordinary zoned buildings no attractiveness at all, so a preserved
        /// old quarter draws nobody unless a landmark happens to sit in it. Small per building on
        /// purpose: one old house should be worth little, a whole quarter a lot. 0 disables it.
        /// Applied by AttractionCrowdingSystem straight after the game recomputes attractiveness.
        /// </summary>
        [SettingsUISlider(min = 0f, max = 25f, step = 1f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int HistoricBuildingAttractiveness { get; set; } = 3;

        /// <summary>
        /// Crowded attractions become less appealing, and a full one takes no more sightseers, so
        /// visitors spread out. See AttractionCrowdingSystem and AttractionCapacitySystem.
        /// </summary>
        [SettingsUISection(SectionMain, GroupDemand)]
        public bool EnableAttractionCrowding { get; set; } = true;

        /// <summary>Visitors move around inside a park instead of freezing where they arrived.</summary>
        [SettingsUISection(SectionMain, GroupDemand)]
        public bool SpreadParkVisitors { get; set; } = true;

        /// <summary>
        /// Percent chance per update that a visitor on a comfortable spot wanders to another. The
        /// system runs 512 times a day, so 8 is a couple of minutes of real time in one place.
        /// </summary>
        [SettingsUIHidden]
        public int ParkVisitorMoveChance { get; set; } = 8;

        /// <summary>
        /// Metres of lawn per visitor. A patch's capacity is its estimated floor area over the
        /// square of this, so larger means parks fill up sooner.
        /// </summary>
        [SettingsUIHidden]
        public float ParkVisitorSpacingMetres { get; set; } = 4f;

        /// <summary>Path searches a single update may start, so a packed park cannot flood a frame.</summary>
        [SettingsUIHidden]
        public int MaxParkVisitorMovesPerUpdate { get; set; } = 256;

        /// <summary>
        /// Multiplier on the visitor capacity game 1.7 gives parks, landmarks and other city-owned
        /// leisure buildings. Most fall back to the game's default of 15, sized for base-game
        /// tourism; at this mod's arrival rates a popular attraction holds over ten times that and
        /// reads as permanently "Too crowded". See VisitorCapacitySystem.
        ///
        /// Defaulted here as well as in SetDefaults, so an upgrade from a build without it gets
        /// the intended value rather than zero.
        /// </summary>
        [SettingsUISlider(min = 1f, max = 30f, step = 1f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int VisitorCapacityMultiplier { get; set; } = 10;

        /// <summary>Upper bound on tourist citizens.</summary>
        [SettingsUISlider(min = 1500f, max = 100000f, step = 500f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int MaximumTourists { get; set; } = 60000;

        /// <summary>Bias toward families and groups rather than lone travellers.</summary>
        [SettingsUISlider(min = 0f, max = 100f, step = 25f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int PreferLargerTouristGroups { get; set; } = 50;

        /// <summary>
        /// How strongly visitors are pushed toward shops rather than parks.
        ///
        /// Tourists never shop in the base game: the behaviour system picks shopping over leisure,
        /// but only for a household that has a need, and needs are generated from household stock
        /// running down — which a tourist household never has. Zero restores that behaviour.
        /// </summary>
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int TouristShoppingChance { get; set; } = 25;

        /// <summary>
        /// What a hotel room costs per night, as a percentage of the game's own rate.
        ///
        /// The game charges lodging consumed per day times the market price of lodging, which works
        /// out at 1,500 a night — expensive next to what the rest of the economy charges. Lowering
        /// this reduces the room rate, and because spending is expressed against the room rate, it
        /// scales what visitors carry along with it.
        /// </summary>
        [SettingsUISlider(min = 10f, max = 200f, step = 5f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int LodgingCostPercent { get; set; } = 75;

        /// <summary>
        /// Money a visitor carries for shopping, leisure and fares each night, as a percentage of
        /// the room rate.
        ///
        /// Expressed against the room rate rather than as a flat sum so the two stay in proportion:
        /// repricing rooms reprices the whole wallet. 100% means a visitor budgets as much for the
        /// city as for the bed.
        /// </summary>
        [SettingsUISlider(min = 0f, max = 400f, step = 10f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int SpendingPerNightPercent { get; set; } = 150;

        /// <summary>
        /// How much visitors differ in how much money they bring, as a percentage of the budget.
        ///
        /// The poorest arrival always carries a full budget; this widens the range above that. At
        /// 0 every visitor carries exactly the same amount.
        /// </summary>
        [SettingsUIHidden]
        public int WealthVariationPercent { get; set; } = 200;

        /// <summary>
        /// What a visit to a leisure venue costs, as a percentage of the game's own price.
        ///
        /// Leisure is far and away the largest drain on a visitor's wallet — measured at roughly
        /// 24,000 per household per in-game day against a budget that allowed 1,050, which emptied
        /// wallets in under a day and evicted the visitor as TouristNoMoney long before their stay
        /// was up. Lowering this is what lets a visitor last the length of stay they were given.
        ///
        /// Scales the venue's consumption per visit, which is what the charge is computed from —
        /// the same relationship as rooms, where the nightly rate is derived from lodging consumed
        /// rather than authored directly. Below about 10% it stops biting, because the game floors
        /// the amount consumed per visit at one unit.
        /// </summary>
        /// Defaulted here as well as in SetDefaults, because a player upgrading from a build
        /// without this setting has no saved value for it and takes whatever the constructor
        /// leaves. Leaving that at 100 would ship the fix switched off for exactly the saves that
        /// need it.
        [SettingsUISlider(min = 5f, max = 200f, step = 5f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int LeisureCostPercent { get; set; } = 20;

        /// <summary>
        /// How long a cruise ship's passengers stay ashore, in in-game hours.
        ///
        /// Hours rather than days because a day was too coarse to steer: one in-game day is over an
        /// hour of real play, so the shortest possible visit was also a very long one. The ship is
        /// held at the quay for up to the whole period (it sails early once everyone is back, or
        /// when full), which is why the ceiling is low — a vessel parked for days is a vessel doing
        /// nothing, and the line's other ships bunch up behind it.
        /// </summary>
        [SettingsUISlider(min = 8f, max = 48f, step = 1f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int CruiseShoreLeaveHours { get; set; } = 12;

        /// <summary>
        /// How many passengers the cruise ship holds.
        ///
        /// The capacity of the mod's own Cruise Ship prefab (CruiseLineSystem keeps it in step), and
        /// the complement a load at the map edge sails with once that many visitors are aboard.
        /// </summary>
        [SettingsUISlider(min = 100f, max = 5000f, step = 100f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDemand)]
        public int CruiseShipCapacity { get; set; } = 1500;

        /// <summary>
        /// Service capacity given to leisure venues.
        ///
        /// Kept hidden and left at its default, because it is a much weaker lever than it looks —
        /// see LeisurePricingSystem. Prefer LeisureCostPercent for changing what a visit costs.
        /// </summary>
        [SettingsUIHidden]
        public int LeisureCapacityMultiplier { get; set; } = 4;

        // ---- How they get here ----

        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupRouting)]
        public int ArrivalWeightRoad { get; set; } = 5;

        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupRouting)]
        public int ArrivalWeightTrain { get; set; } = 20;

        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupRouting)]
        public int ArrivalWeightAir { get; set; } = 35;

        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupRouting)]
        public int ArrivalWeightShip { get; set; } = 35;

        /// <summary>Share of tourist groups that bring a car.</summary>
        [SettingsUISlider(min = 0f, max = 100f, step = 5f, unit = "percentage")]
        [SettingsUISection(SectionMain, GroupRouting)]
        public int TouristCarChance { get; set; } = 50;

        // ---- Hotels ----

        /// <summary>Multiplies rooms per hotel. 1 leaves hotels at their normal size.</summary>
        [SettingsUISlider(min = 1f, max = 10f, step = 1f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupHotels)]
        public int HotelRoomMultiplier { get; set; } = 1;

        /// <summary>
        /// Adds dedicated hotel and motel zones and moves the game's lodging buildings into them.
        /// </summary>
        [SettingsUISection(SectionMain, GroupHotels)]
        public bool EnableHotelZones { get; set; } = true;

        /// <summary>Surge of extra visitors when a hotel opens, so it can fill before folding.</summary>
        [SettingsUISection(SectionMain, GroupHotels)]
        public bool EnableHotelWelcome { get; set; } = true;

        // ---- Length of stay ----

        /// <summary>Average nights a tourist with a room stays.</summary>
        [SettingsUISlider(min = 1f, max = 14f, step = 1f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupStay)]
        public int AverageStayDays { get; set; } = 5;

        // ---- Residents travelling ----

        [SettingsUISection(SectionMain, GroupOutbound)]
        public bool EnableResidentHolidays { get; set; } = true;

        /// <summary>Extra holiday departures per 1,000 households per day.</summary>
        [SettingsUISlider(min = 0f, max = 250f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupOutbound)]
        [SettingsUIDisableByCondition(typeof(TourismOverhaulSetting), nameof(HolidaysDisabled))]
        public int HolidayTripsPerThousandHouseholds { get; set; } = 100;

        // ---- Display ----

        [SettingsUISection(SectionMain, GroupDisplay)]
        public bool HighlightTourists { get; set; } = false;

        [SettingsUISection(SectionMain, GroupDisplay)]
        [SettingsUIDisableByCondition(typeof(TourismOverhaulSetting), nameof(HighlightDisabled))]
        public bool HighlightTouristVehicles { get; set; } = true;

        [SettingsUISlider(min = 0f, max = 255f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDisplay)]
        [SettingsUIDisableByCondition(typeof(TourismOverhaulSetting), nameof(HighlightDisabled))]
        public int MarkerRed { get; set; } = 0;

        [SettingsUISlider(min = 0f, max = 255f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDisplay)]
        [SettingsUIDisableByCondition(typeof(TourismOverhaulSetting), nameof(HighlightDisabled))]
        public int MarkerGreen { get; set; } = 220;

        [SettingsUISlider(min = 0f, max = 255f, step = 5f, unit = "integer")]
        [SettingsUISection(SectionMain, GroupDisplay)]
        [SettingsUIDisableByCondition(typeof(TourismOverhaulSetting), nameof(HighlightDisabled))]
        public int MarkerBlue { get; set; } = 255;

        // ---- Troubleshooting ----

        /// <summary>Writes a periodic tourism breakdown to the mod log.</summary>
        [SettingsUISection(SectionMain, GroupReporting)]
        public bool DiagnosticLogging { get; set; } = false;

        /// <summary>
        /// Puts every setting back to its default, after asking. Write-only, so it is a button and
        /// is never written to the settings file.
        /// </summary>
        [SettingsUIButton]
        [SettingsUIConfirmation]
        [SettingsUISection(SectionMain, GroupReporting)]
        public bool ResetSettings
        {
            set
            {
                SetDefaults();
                ApplyAndSave();
            }
        }

        // ================================================================ hidden
        //
        // Fixed values. These were sliders during development; none of them is a choice a player
        // benefits from making, and several are simply "should the mod work".

        /// <summary>Core arrival fix. Off means 80% of arrivals are discarded, as in the base game.</summary>
        [SettingsUIHidden]
        public bool FixArrivalRouting { get; set; } = true;

        /// <summary>
        /// Gives the tourist target search a usable origin radius.
        ///
        /// The base game searches with a radius of zero, so any arrival not standing directly on a
        /// pedestrian lane finds nothing and is evicted on its first attempt. That is why air and
        /// sea arrivals fail at 94-98% while road arrivals fail at 34%. Off restores the base game
        /// behaviour, including the single-shot eviction.
        /// </summary>
        [SettingsUIHidden]
        public bool FixTouristTargetSearch { get; set; } = true;

        /// <summary>
        /// Frees hotel rooms still held by households that have no one left in them.
        ///
        /// Availability is computed as rooms minus the length of the hotel's renter list, so a
        /// household that empties without leaving that list holds its room forever. Off leaves the
        /// rooms permanently occupied.
        /// </summary>
        [SettingsUIHidden]
        public bool ReclaimAbandonedHotelRooms { get; set; } = true;

        /// <summary>Use the arrival mix weights rather than spreading evenly.</summary>
        [SettingsUIHidden]
        public bool PreferAirAndSea { get; set; } = true;

        /// <summary>Shift arrivals away from congested connections.</summary>
        [SettingsUIHidden]
        public bool LoadAwareArrivals { get; set; } = true;

        /// <summary>Waiting tourists per connection at which a route's share halves.</summary>
        [SettingsUIHidden]
        public int ArrivalBacklogSensitivity { get; set; } = 25;

        /// <summary>Core demand fix.</summary>
        [SettingsUIHidden]
        public bool FixTouristDemand { get; set; } = true;

        /// <summary>Occupancy the city sizes demand against.</summary>
        [SettingsUIHidden]
        public int HotelRoomDemandOccupancy { get; set; } = 80;

        /// <summary>Stands down the native spawner, which leaks dead households.</summary>
        [SettingsUIHidden]
        public bool ReplaceNativeSpawner { get; set; } = true;

        [SettingsUIHidden]
        public int HotelWelcomeDays { get; set; } = 7;

        [SettingsUIHidden]
        public int HotelWelcomeBoost { get; set; } = 100;

        [SettingsUIHidden]
        public int HotelWelcomeStock { get; set; } = 200;

        /// <summary>Stops an out-of-stock hotel dropping to 0% efficiency, which is unrecoverable.</summary>
        [SettingsUIHidden]
        public bool EnableHotelEfficiencyFloor { get; set; } = true;

        [SettingsUIHidden]
        public int HotelEfficiencyFloor { get; set; } = 50;

        /// <summary>Rehouses guests of a closed hotel rather than evicting them from the city.</summary>
        [SettingsUIHidden]
        public bool RebookDisplacedTourists { get; set; } = true;

        [SettingsUIHidden]
        public int MaxRebookingsPerUpdate { get; set; } = 128;


        /// <summary>Sizes arrival wallets against the live hotel rate.</summary>
        [SettingsUIHidden]
        public bool FixTouristBudget { get; set; } = true;

        /// <summary>Nights of lodging a tourist arrives able to pay for.</summary>
        [SettingsUIHidden]
        public int TouristBudgetDays { get; set; } = 5;

        /// <summary>Raises lodging building demand so hotels get zoned sooner.</summary>
        [SettingsUIHidden]
        public bool FixHotelDemand { get; set; } = true;

        /// <summary>
        /// Hotel rooms the city should have per visiting party (household), not per citizen — a
        /// room holds a whole household. TouristEconomySystem divides by the measured party size
        /// before handing the game its per-citizen figure.
        /// </summary>
        [SettingsUIHidden]
        public float HotelRoomsPerTourist { get; set; } = 1.2f;

        /// <summary>Implements the game's unused length-of-stay timer.</summary>
        [SettingsUIHidden]
        public bool FixLengthOfStay { get; set; } = true;

        /// <summary>Reports real tourist figures rather than the base game's inflated ones.</summary>
        [SettingsUIHidden]
        public bool FixReporting { get; set; } = true;

        [SettingsUIHidden]
        public int HolidayMinimumSavings { get; set; } = 2000;

        [SettingsUIHidden]
        public float MarkerSize { get; set; } = 3f;

        [SettingsUIHidden]
        public int MarkerOpacity { get; set; } = 85;

        // ================================================================ misc

        /// <summary>Marker colour assembled from the channel sliders.</summary>
        public UnityEngine.Color GetMarkerColor()
        {
            return new UnityEngine.Color(
                UnityEngine.Mathf.Clamp01(MarkerRed / 255f),
                UnityEngine.Mathf.Clamp01(MarkerGreen / 255f),
                UnityEngine.Mathf.Clamp01(MarkerBlue / 255f),
                UnityEngine.Mathf.Clamp01(MarkerOpacity / 100f));
        }

        public bool RoutingDisabled() => !FixArrivalRouting;

        public bool LoadAwarenessDisabled() => !FixArrivalRouting || !LoadAwareArrivals;

        public bool ArrivalMixDisabled() => !FixArrivalRouting || !PreferAirAndSea;

        public bool DemandDisabled() => !FixTouristDemand;

        public bool StayDisabled() => !FixLengthOfStay;

        public bool BudgetDisabled() => !FixTouristBudget;

        public bool HotelDemandDisabled() => !FixHotelDemand;

        public bool HighlightDisabled() => !HighlightTourists;


        public bool RebookingDisabled() => !RebookDisplacedTourists;

        public bool EfficiencyFloorDisabled() => !EnableHotelEfficiencyFloor;

        public bool HolidaysDisabled() => !EnableResidentHolidays;

        public override void SetDefaults()
        {
            // Shown
            TouristsPerThousandCitizens = 60;
            MaximumTourists = 60000;
            PreferLargerTouristGroups = 50;
            LodgingCostPercent = 75;
            SpendingPerNightPercent = 150;
            WealthVariationPercent = 200;

            // 20% of the authored price. Measured burn was ~23x the budgeted allowance, and the
            // consumption floor at LeisureSystem:102 caps how far this can usefully go, so this is
            // most of the available travel rather than a cautious first step.
            LeisureCostPercent = 20;
            LeisureCapacityMultiplier = 4;
            CruiseShoreLeaveHours = 12;
            CruiseShipCapacity = 1500;

            ArrivalWeightRoad = 5;
            ArrivalWeightTrain = 20;
            ArrivalWeightAir = 35;
            ArrivalWeightShip = 35;
            TouristCarChance = 50;

            HotelRoomMultiplier = 1;
            EnableHotelZones = true;
            EnableHotelWelcome = true;

            AverageStayDays = 5;

            EnableResidentHolidays = true;
            HolidayTripsPerThousandHouseholds = 100;

            HighlightTourists = false;
            HighlightTouristVehicles = true;
            MarkerRed = 0;
            MarkerGreen = 220;
            MarkerBlue = 255;

            DiagnosticLogging = false;

            // Hidden
            FixArrivalRouting = true;
            FixTouristTargetSearch = true;
            ReclaimAbandonedHotelRooms = true;
            PreferAirAndSea = true;
            LoadAwareArrivals = true;
            ArrivalBacklogSensitivity = 25;

            FixTouristDemand = true;
            TouristShoppingChance = 25;
            HistoricBuildingAttractiveness = 3;
            EnableAttractionCrowding = true;
            SpreadParkVisitors = true;
            ParkVisitorMoveChance = 8;
            ParkVisitorSpacingMetres = 4f;
            MaxParkVisitorMovesPerUpdate = 256;
            VisitorCapacityMultiplier = 10;
            HotelRoomDemandOccupancy = 80;
            ReplaceNativeSpawner = true;

            HotelWelcomeDays = 7;
            HotelWelcomeBoost = 100;
            HotelWelcomeStock = 200;

            EnableHotelEfficiencyFloor = true;
            HotelEfficiencyFloor = 50;

            RebookDisplacedTourists = true;
            MaxRebookingsPerUpdate = 128;


            FixTouristBudget = true;
            TouristBudgetDays = 5;
            FixHotelDemand = true;
            HotelRoomsPerTourist = 1.2f;

            FixLengthOfStay = true;
            FixReporting = true;

            HolidayMinimumSavings = 2000;

            MarkerSize = 3f;
            MarkerOpacity = 85;
        }
    }
}
