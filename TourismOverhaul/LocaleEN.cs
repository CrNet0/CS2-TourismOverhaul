using System.Collections.Generic;
using Colossal;

namespace TourismOverhaul
{
    public sealed class LocaleEN : IDictionarySource
    {
        private readonly TourismOverhaulSetting m_Setting;

        public LocaleEN(TourismOverhaulSetting setting)
        {
            m_Setting = setting;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts)
        {
            return new Dictionary<string, string>
            {
                // Zone prefabs are named through the asset keys, not the settings ones. Without
                // these the zones appear in the zoning menu as unlabelled tiles.
                { "Assets.NAME[TourismOverhaul Finance]", "Tourism Finance" },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Finance]",
                    "Where visitors are spending their money: hotels, shops, transport fares and " +
                    "everything else."
                },
                { "Infoviews.INFOVIEW[TourismOverhaul Finance]", "Tourism Finance" },

                // One zone per theme per kind, the same way the game's own zones are split, so each
                // appears under its own theme in the zoning menu. Both carry the same name, as the
                // stock European and North American zones do — the theme is what the toolbar's own
                // theme filter and the badge on the tile say.
                { "Assets.NAME[TourismOverhaul Hotels EU]", "Hotels" },
                { "Assets.NAME[TourismOverhaul Hotels NA]", "Hotels" },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Hotels EU]",
                    "A commercial zone for hotels. Only hotels are built here, and hotels are no " +
                    "longer built in ordinary commercial zones."
                },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Hotels NA]",
                    "A commercial zone for hotels. Only hotels are built here, and hotels are no " +
                    "longer built in ordinary commercial zones."
                },
                { "Assets.NAME[TourismOverhaul Motels EU]", "Motels" },
                { "Assets.NAME[TourismOverhaul Motels NA]", "Motels" },
                { "Assets.NAME[TourismOverhaul Hotel Towers EU]", "Hotel Skyscrapers" },
                { "Assets.NAME[TourismOverhaul Hotel Towers NA]", "Hotel Skyscrapers" },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Hotel Towers EU]",
                    "A high-density zone for hotel towers: the city's skyscrapers with rooftop pools " +
                    "and hotel signs, built only as hotels here. Needs the height and land value of a " +
                    "downtown block."
                },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Hotel Towers NA]",
                    "A high-density zone for hotel towers: the city's skyscrapers with rooftop pools " +
                    "and hotel signs, built only as hotels here. Needs the height and land value of a " +
                    "downtown block."
                },

                // A drawn line's name in the transport list. NameSystem:544 composes the key as
                // RoutePrefab.m_LocaleID + "[" + prefab.name + "]" and passes the route number as a
                // NUMBER argument, so the key is the shared "Assets.ROUTE_NAME" prefix with our
                // prefab name, and the value needs the {NUMBER} token the stock lines use ("Ship
                // line 3"). Without this entry the list shows the raw key.
                //
                // Note the space in the prefab name is part of the key.
                {
                    "Assets.ROUTE_NAME[TourismOverhaul PassengerCruiseLine]",
                    "Cruise line {NUMBER}"
                },

                { "Assets.NAME[TourismOverhaul PassengerCruiseLine]", "Passenger Cruise Line" },
                { "Assets.NAME[TourismOverhaul CruiseShip]", "Cruise Ship" },
                {
                    "Assets.DESCRIPTION[TourismOverhaul CruiseShip]",
                    "The cruise line's own ship. It carries as many passengers as the Cruise ship " +
                    "passengers setting says, and only ever serves the cruise line."
                },
                {
                    "Assets.DESCRIPTION[TourismOverhaul PassengerCruiseLine]",
                    "Connects navigation points and harbors to create a cruise ship route over a " +
                    "seaway. Cruise ships arrive carrying their own passengers, who come ashore to " +
                    "visit your city and reboard before the ship departs.\n\n" +
                    "Draw one line only, from a sea outside connection to a single harbor. The " +
                    "tool disappears once a cruise line exists, and returns if you delete it."
                },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Motels EU]",
                    "A commercial zone for motels. Smaller and cheaper than hotels, and well suited " +
                    "to roadside plots near your outside connections."
                },
                {
                    "Assets.DESCRIPTION[TourismOverhaul Motels NA]",
                    "A commercial zone for motels. Smaller and cheaper than hotels, and well suited " +
                    "to roadside plots near your outside connections."
                },

                // Row labels for the Tourism and Tourism Finance info-view panels. The frontend
                // reads these through the game's own translate() with the English text as its
                // fallback, so a locale that omits one still renders rather than showing the key.
                { "TourismOverhaul.PANEL[TouristsInCity]", "Tourists in city" },
                { "TourismOverhaul.PANEL[HotelRoomsFree]", "Hotel rooms free" },
                { "TourismOverhaul.PANEL[Occupancy]", "Occupancy" },
                { "TourismOverhaul.PANEL[LocalCimsAway]", "Local cims away" },
                { "TourismOverhaul.PANEL[ArrivalsByMode]", "Arrivals by mode" },
                { "TourismOverhaul.PANEL[Road]", "Road" },
                { "TourismOverhaul.PANEL[Train]", "Train" },
                { "TourismOverhaul.PANEL[Plane]", "Plane" },
                { "TourismOverhaul.PANEL[Sea]", "Sea" },
                { "TourismOverhaul.PANEL[TouristSpending]", "Tourist spending" },
                { "TourismOverhaul.PANEL[Hotels]", "Hotels" },
                { "TourismOverhaul.PANEL[Shops]", "Shops" },
                { "TourismOverhaul.PANEL[Fares]", "Fares" },
                { "TourismOverhaul.PANEL[Leisure]", "Leisure" },
                { "TourismOverhaul.PANEL[Unattributed]", "Unattributed" },

                // Sailing time and shore party size on a docked cruise ship's panel.
                { "TourismOverhaul.PANEL[CruiseDeparture]", "Departs" },
                { "TourismOverhaul.PANEL[CruiseAshore]", "Passengers ashore" },

                // The tourist demand bar and its +/- factor list. Factor keys are the mod's own
                // rather than Game.Simulation.DemandFactor: that enum's TouristDemand member is
                // declared and never written by the game, and its label is not ours to control.
                { "TourismOverhaul.DEMAND[Title]", "Tourist Demand" },

                // Shown in the Demand page's detail pane when the tourism section is hovered.
                //
                // The section title and this description are both drawn by the mod rather than
                // looked up by the game. Ten candidate namespaces were registered at once to find
                // the key format the native section builds, and none of them rendered — so the
                // game does not derive either string from the demand type's name, and there is
                // nothing for a locale entry to hook into. See ui/src/mods/tourist-demand.tsx.
                {
                    "TourismOverhaul.DEMAND[Description]",
                    "Tourist demand is the city's demand for new hotels and motels, the figure the " +
                    "game builds them on. While it shows, hotels and motels are built in their zones " +
                    "(or empty ones reopen); when it is empty, none will be. It rises once your hotels " +
                    "are about 85% full, or when visitors outnumber the rooms for them."
                },
                // Neutral nouns, as every native demand factor is. The sign carries the direction,
                // so a judgement in the label makes "+" read as approval of a problem.
                { "TourismOverhaul.DEMAND[NoRooms]", "Lodging Shortage" },
                { "TourismOverhaul.DEMAND[Attractiveness]", "Attractiveness" },
                { "TourismOverhaul.DEMAND[EmptyRooms]", "Empty Hotel Rooms" },
                { "TourismOverhaul.DEMAND[AtCeiling]", "Visitors Already Here" },
                { "TourismOverhaul.DEMAND[Connections]", "Ways Into The City" },

                { m_Setting.GetSettingsLocaleID(), "Tourism Overhaul" },
                { m_Setting.GetOptionTabLocaleID(TourismOverhaulSetting.SectionMain), "Main" },

                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupRouting),
                    "Arrivals"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupDemand),
                    "Tourist demand"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupBudget),
                    "Tourist spending"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupStay),
                    "Length of stay"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupReporting),
                    "Reporting"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupDisplay),
                    "Display"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupHotels),
                    "Hotels"
                },
                {
                    m_Setting.GetOptionGroupLocaleID(TourismOverhaulSetting.GroupOutbound),
                    "Residents travelling"
                },

                // ---- A
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixArrivalRouting)),
                    "Fix arrival routing"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixArrivalRouting)),
                    "The base game sends 50% of tourists to air connections and 30% to sea connections. " +
                    "If your city has no airport or harbour those arrivals are discarded instead of " +
                    "being rerouted, so most tourists never appear. This redistributes the share across " +
                    "the connection types your city actually has."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.PreferAirAndSea)),
                    "Prefer air and sea"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.PreferAirAndSea)),
                    "Use the arrival mix below to decide how tourists reach the city. Turn off to " +
                    "spread arrivals evenly across every connection type you have."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightRoad)),
                    "Arrivals by road"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightRoad)),
                    "Relative weight for road arrivals. The base game uses 10 against 10 rail, " +
                    "50 air and 30 sea.\n\n" +
                    "Note that road arrivals are the ones handed a car, so lowering this is the " +
                    "main way to reduce tourist traffic. It cannot remove it entirely: the game " +
                    "gives a car to anyone arriving at a connection carrying the road flag, and " +
                    "many connections serve road alongside rail or sea. Use \"Tourists arriving " +
                    "with a car\" for direct control."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightTrain)),
                    "Arrivals by rail"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightTrain)),
                    "Relative weight for rail arrivals."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightAir)),
                    "Arrivals by air"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightAir)),
                    "Relative weight for air arrivals."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightShip)),
                    "Arrivals by sea"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ArrivalWeightShip)),
                    "Relative weight for sea arrivals.\n\n" +
                    "These four are relative to each other, not percentages — only the connection " +
                    "types your city actually has receive a share, and the rest is redistributed."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.TouristCarChance)),
                    "Tourists arriving with a car"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.TouristCarChance)),
                    "Share of tourist groups that bring a car.\n\n" +
                    "The base game hands one to every household arriving at a connection carrying " +
                    "the road flag — no dice roll, and including connections that also serve rail " +
                    "or sea, so a visitor who came by train still drives. 100% is that behaviour " +
                    "unchanged.\n\n" +
                    "Lower it and the rest travel by public transport, taxi and on foot. Each " +
                    "group's outcome is fixed, so a family keeps or loses its car for the whole " +
                    "visit rather than flickering."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.LoadAwareArrivals)),
                    "Reroute around congestion"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.LoadAwareArrivals)),
                    "The base game has no capacity concept for outside connections — a saturated " +
                    "airport keeps receiving its full share, and arrivals that cannot travel " +
                    "onward from it are deleted rather than rerouted.\n\n" +
                    "This measures how many tourists are still waiting at each connection and " +
                    "shifts arrivals toward routes that are moving."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ArrivalBacklogSensitivity)),
                    "Congestion sensitivity"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ArrivalBacklogSensitivity)),
                    "Tourists waiting at a connection before that route's share is halved. Lower " +
                    "values reroute sooner; higher values tolerate busier entrances. Counted per " +
                    "connection, so three airports absorb three times as much before air is throttled."
                },

                // ---- B
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixTouristDemand)),
                    "Scale tourism with city size"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixTouristDemand)),
                    "The base game targets attractiveness x 15 tourists, which caps at 1500 because " +
                    "attractiveness itself caps at 100. That is under 1% of a large city. This tops " +
                    "arrivals up toward a target that scales with population."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.TouristsPerThousandCitizens)),
                    "Tourists per 1000 citizens"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.TouristsPerThousandCitizens)),
                    "Tourist citizens supported per 1000 residents at full attractiveness. " +
                    "Scales down proportionally as attractiveness drops."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MaximumTourists)),
                    "Maximum tourists"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MaximumTourists)),
                    "Hard ceiling on tourist citizens, regardless of population and attractiveness."
                },

                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelRoomDemandOccupancy)),
                    "Hotel rooms attract tourists"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelRoomDemandOccupancy)),
                    "Occupancy the city aims to fill its hotel rooms to.\n\n" +
                    "Building rooms raises the tourist target, so opening a hotel draws new " +
                    "visitors instead of taking them from the hotel down the road — which is what " +
                    "stops new hotels folding before they fill. Still scaled by attractiveness, " +
                    "so rooms alone will not fill an unappealing city.\n\n" +
                    "Set to 0 to size tourist demand on population alone."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.EnableAttractionCrowding)),
                    "Crowded places lose their appeal"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.EnableAttractionCrowding)),
                    "Attractions become less appealing the busier they get, so visitors spread " +
                    "across your city instead of all piling into the same few places.\n\n" +
                    "The base game never notices how full somewhere already is, so the single most " +
                    "attractive park stays the first choice however packed it becomes.\n\n" +
                    "Once a place is full, sightseers are sent to another attraction that has " +
                    "room. \"Attraction and park visitor capacity\" sets how many it can hold."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.VisitorCapacityMultiplier)),
                    "Attraction and park visitor capacity"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.VisitorCapacityMultiplier)),
                    "Multiplies how many visitors parks, landmarks and other city leisure " +
                    "buildings can hold.\n\n" +
                    "Most of them hold only 15 in the base game, which is sized for its own " +
                    "trickle of tourists. With the visitors this mod brings, a popular " +
                    "attraction fills ten times over and shows \"Too crowded\" all the time, " +
                    "which lowers what every visit is worth and turns new visitors away.\n\n" +
                    "Shops, restaurants and amusement rides are not changed. Raise this if your " +
                    "attractions still show \"Too crowded\"; lower it to send visitors to more " +
                    "places."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.SpreadParkVisitors)),
                    "Visitors spread out inside parks"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.SpreadParkVisitors)),
                    "Stops popular parks turning into one solid crowd.\n\n" +
                    "Visitors inside a park move off an over-full patch of lawn to another " +
                    "spot in the park. Everyone stays visible — nobody is removed."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HistoricBuildingAttractiveness)),
                    "Historical building appeal"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HistoricBuildingAttractiveness)),
                    "How much each building you have marked as historical adds to city " +
                    "attractiveness.\n\n" +
                    "In the base game, ordinary buildings contribute nothing — attractiveness comes " +
                    "almost entirely from parks and signature landmarks. A beautifully preserved " +
                    "old quarter draws no visitors at all unless a landmark happens to sit inside " +
                    "it.\n\n" +
                    "Marking a building historical already says something about its character. Now " +
                    "it draws visitors too. Deliberately small per building: one old house should " +
                    "be worth very little, a whole preserved quarter worth travelling for. Set to " +
                    "0 to turn it off."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.TouristShoppingChance)),
                    "Shopping over sightseeing"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.TouristShoppingChance)),
                    "How often visitors head for the shops instead of a park or attraction.\n\n" +
                    "Tourists never shop in the base game. Citizens choose shopping over leisure " +
                    "whenever their household wants something, but that want comes from supplies " +
                    "running low at home — and a visitor has no home and no cupboard, so it never " +
                    "happens. They sightsee for the whole visit and their money never reaches your " +
                    "shops.\n\n" +
                    "Raise this and your commercial districts will start earning from tourism. " +
                    "Set to 0 for the base game's behaviour."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.PreferLargerTouristGroups)),
                    "Prefer larger tourist groups"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.PreferLargerTouristGroups)),
                    "Tourists arrive as households, and the base game picks the household template " +
                    "at random — mostly small ones, averaging under two people.\n\n" +
                    "Raising this favours families and groups, so more tourists arrive for the " +
                    "same number of households. That is much cheaper for the simulation: a family " +
                    "of four needs one hotel room and one route, where four lone travellers need " +
                    "four of each. Set to 0 for the base game's random pick."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.EnableHotelWelcome)),
                    "New hotels get an opening boost"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.EnableHotelWelcome)),
                    "A hotel pays a full payroll from the day it opens but only earns per guest, " +
                    "so a new one often goes bankrupt before word gets around.\n\n" +
                    "This brings a surge of extra visitors to the city when a hotel opens — " +
                    "genuinely additional tourists, not the ones already staying elsewhere, so " +
                    "existing hotels are not emptied to fill the new one."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeDays)),
                    "Opening boost length (days)"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeDays)),
                    "How long the surge lasts. After it lapses the hotel has to hold its guests on " +
                    "the city's ordinary appeal."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeBoost)),
                    "Opening boost size"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeBoost)),
                    "Extra visitors during the boost, as a percentage of the new hotel's rooms. " +
                    "At 100% the city draws enough additional tourists to fill it."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeStock)),
                    "Opening stock"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelWelcomeStock)),
                    "Food kept in a new hotel's storage while it is opening.\n\n" +
                    "Hotels turn food into lodging, and a new one opens with an empty larder — it " +
                    "cannot serve guests until deliveries start arriving, and often folds first. " +
                    "The building complains about customers when the real problem is an empty " +
                    "pantry. Once the opening period ends it buys its own supplies like any other " +
                    "business."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ReplaceNativeSpawner)),
                    "Replace the base game's tourist spawner"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ReplaceNativeSpawner)),
                    "The base game's tourist spawner picks household templates without excluding " +
                    "the dynamic ones, which cannot be given citizens. Those households are never " +
                    "cleaned up either, so they pile up for the life of the save — roughly two " +
                    "out of every three tourists it creates.\n\n" +
                    "This stands it down, since this mod's own spawner already covers demand, and " +
                    "clears out the dead households it left behind."
                },

                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.EnableHotelZones)),
                    "Hotel and motel zones"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.EnableHotelZones)),
                    "Adds two zones to the zoning menu — Hotels and Motels — and moves the game's " +
                    "lodging buildings into them.\n\n" +
                    "The game already has 80 hotel and motel buildings, but they sit among the " +
                    "ordinary shops in commercial zones, so zoning commercial gives you a hotel " +
                    "only now and then. With these zones, hotels appear where you zone for them, " +
                    "and stop turning up at random elsewhere.\n\n" +
                    "Note that zoning is stored per cell, so a save with hotel zoning painted will " +
                    "have unrecognised cells if this mod is later removed."
                },

                // ---- E
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixTouristBudget)),
                    "Give tourists a realistic budget"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixTouristBudget)),
                    "Hotels charge 100 x the market price of Lodging per night, often well over " +
                    "1000, while the base game gives each tourist household a one-off wallet of " +
                    "0-2000 that never grows. Most arrivals therefore cannot afford a single " +
                    "night and are thrown out the same day for having no money.\n\n" +
                    "This sizes arrival wallets against the actual nightly rate, so tourists can " +
                    "pay for the stay they came for. It is usually the single change that lets " +
                    "tourist numbers climb instead of churning."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.TouristBudgetDays)),
                    "Nights a tourist can afford"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.TouristBudgetDays)),
                    "How many nights of hotel cost each arriving household carries. Never drops " +
                    "below the average stay, since a tourist who runs out of money leaves early " +
                    "regardless of their planned stay."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.LodgingCostPercent)),
                    "Hotel room cost"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.LodgingCostPercent)),
                    "What a room costs per night, against the base game's own rate.\n\n" +
                    "The base game works out at around ¢1,500 a night, which is steep next to what " +
                    "the rest of the economy charges for anything. Lower this and rooms get " +
                    "cheaper — and because spending money is set against the room rate, visitors " +
                    "carry proportionally less too, so the whole tourist economy scales together " +
                    "instead of drifting apart.\n\n" +
                    "Hotels earn less per guest at lower settings. That is the honest cost of " +
                    "cheaper rooms."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.LeisureCostPercent)),
                    "Leisure venue cost"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.LeisureCostPercent)),
                    "What a visit to a museum, park, bar or other leisure venue costs, against the " +
                    "base game's own price.\n\n" +
                    "Leisure is by far the biggest drain on a visitor's wallet. Visitors have no " +
                    "cooldown between outings, so they go out constantly, and at the base game's " +
                    "prices they can run themselves broke in under a day and leave long before " +
                    "their stay is up. If your tourist numbers collapse with visitors departing " +
                    "for lack of money, this is the setting to lower.\n\n" +
                    "This applies to residents as well as visitors — the price belongs to the " +
                    "venue, not the customer — so your own citizens get cheaper days out too, and " +
                    "the venues earn less per visit."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.CruiseShoreLeaveHours)),
                    "Cruise shore leave"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.CruiseShoreLeaveHours)),
                    "How long a cruise ship's passengers spend in your city before going back " +
                    "aboard, in hours.\n\n" +
                    "The ship waits at the quay for up to this long, so a long shore leave means " +
                    "fewer sailings and other ships on the line queueing behind it. Passengers are " +
                    "called back a few hours before it sails - about half the stay for a short " +
                    "visit, a smaller share for a long one - and drop whatever they are doing to " +
                    "head for the quay. The ship sails early once everyone is back or it is full, " +
                    "and waits at most an hour past its time for stragglers.\n\n" +
                    "Cruise passengers sleep on the ship, so they never need a hotel room and never " +
                    "compete with your other visitors for one."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.CruiseShipCapacity)),
                    "Cruise ship passengers"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.CruiseShipCapacity)),
                    "How many passengers the cruise ship holds.\n\n" +
                    "The cruise line runs its own Cruise Ship, which looks like the passenger ship " +
                    "but carries exactly this many. Visitors gather at the sea connection while it " +
                    "is away, and it sails for your city as soon as this many are aboard (or when " +
                    "its loading time runs out). Changes apply to the ship already sailing.\n\n" +
                    "These visitors sleep aboard, so they never take a hotel room. They come " +
                    "ashore to shop and to see the sights, and head back to the quay before the " +
                    "ship sails."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.SpendingPerNightPercent)),
                    "Spending money per night"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.SpendingPerNightPercent)),
                    "How much a visitor carries for each night, beyond the room, as a share of the " +
                    "room rate. At 100% they budget as much for your city as for the bed.\n\n" +
                    "Covers shopping, leisure venues and transport fares — tourists pay real ticket " +
                    "prices from the same wallet. A reserve is always added on top, because a " +
                    "household that runs too low stops shopping for the rest of its visit while " +
                    "still occupying a room.\n\n" +
                    "Raise it if you want tourism to show up in your commercial income."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixHotelDemand)),
                    "Build hotels sooner"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixHotelDemand)),
                    "The base game only raises hotel demand once tourists outnumber rooms two to " +
                    "one, so lodging is permanently behind. This raises the threshold, letting " +
                    "commercial zoning produce hotels before rooms run out."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelRoomsPerTourist)),
                    "Rooms wanted per travelling party"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelRoomsPerTourist)),
                    "How many hotel rooms the city considers necessary per visiting party — a " +
                    "family or group shares one room. The base game works out at one room per " +
                    "party. Above 1.0 keeps spare capacity so arrivals always find a room."
                },

                // ---- C
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixLengthOfStay)),
                    "Enable length of stay"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixLengthOfStay)),
                    "The base game never reads its own tourist departure timer, so hotel guests stay " +
                    "until they run out of money. This gives them a real, varied stay length."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.AverageStayDays)),
                    "Average stay (days)"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.AverageStayDays)),
                    "Average nights a tourist with a hotel room stays. Actual stays vary around this."
                },

                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.RebookDisplacedTourists)),
                    "Rehouse guests of closed hotels"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.RebookDisplacedTourists)),
                    "When a hotel goes out of business its guests lose their rooms, and anyone " +
                    "without a room by the evening is thrown out of the city — so a single " +
                    "closure can wipe out thousands of tourists at once.\n\n" +
                    "This moves them into other hotels that still have space first. Guests are " +
                    "only sent home if the city genuinely has no free rooms left."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MaxRebookingsPerUpdate)),
                    "Rehousing speed"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MaxRebookingsPerUpdate)),
                    "How quickly displaced households are rehoused. Higher clears a large closure " +
                    "faster; lower spreads the work out."
                },

                // ---- D
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.FixReporting)),
                    "Fix reported numbers"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.FixReporting)),
                    "The base game's tourism panel shows a figure around eight times larger than the " +
                    "number of tourists it will ever produce, and undercounts tourists who are between " +
                    "destinations. This reports the real values."
                },

                // ---- outbound
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.EnableResidentHolidays)),
                    "Residents take holidays"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.EnableResidentHolidays)),
                    "The base game suppresses out-of-town travel to roughly 1-3% of leisure trips, " +
                    "and blocks it entirely for households with no spare money. This sends more " +
                    "households away on holiday, using the game's own travel behaviour — they " +
                    "head to a real outside connection and come home afterwards."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HolidayTripsPerThousandHouseholds)),
                    "Holiday departures"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HolidayTripsPerThousandHouseholds)),
                    "Extra departures per 1,000 eligible households per day, on top of whatever the " +
                    "base game already sends. Set to 0 for vanilla behaviour.\n\n" +
                    "How many are away at once depends on this rate and on how long each trip " +
                    "lasts, which the base game controls — so watch \"Local cims away\" in the " +
                    "Tourism info view and adjust until it looks right for your city."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HolidayMinimumSavings)),
                    "Minimum savings to travel"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HolidayMinimumSavings)),
                    "Households with less money than this are never sent away, keeping the base " +
                    "game's principle that holidays are for those who can afford them."
                },

                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.DiagnosticLogging)),
                    "Diagnostic logging"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.DiagnosticLogging)),
                    "Writes a daily tourism breakdown to TourismOverhaul.log — arrivals, empty " +
                    "households, free rooms, and why tourists are leaving. Useful when tourist " +
                    "numbers are not behaving as expected."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.ResetSettings)),
                    "Reset all settings"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.ResetSettings)),
                    "Puts every Tourism Overhaul setting back to its default.\n\n" +
                    "Your city is not changed, and tourists already in it finish their stay. For " +
                    "fewer tourists than the default, lower \"Tourists per 1000 citizens\"."
                },
                {
                    m_Setting.GetOptionWarningLocaleID(nameof(TourismOverhaulSetting.ResetSettings)),
                    "Reset every Tourism Overhaul setting to its default?"
                },

                // ---- display
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HighlightTourists)),
                    "Mark tourists"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HighlightTourists)),
                    "Draws a coloured ring on the ground under each tourist so they can be told " +
                    "apart from residents at a glance. The ring uses the game's own overlay " +
                    "renderer, so its colour is fully configurable, unlike the built-in hover " +
                    "outline whose colour is shared across the whole game."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HighlightTouristVehicles)),
                    "Mark tourist vehicles"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HighlightTouristVehicles)),
                    "Also mark the vehicle a tourist is riding. A bus or train carrying a single " +
                    "tourist is marked as a whole, since the ring applies to the vehicle."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MarkerSize)),
                    "Marker size"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MarkerSize)),
                    "Diameter of the ring, in metres. Larger rings are easier to spot when zoomed out."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MarkerRed)),
                    "Marker colour: red"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MarkerRed)),
                    "Red channel, 0 to 255."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MarkerGreen)),
                    "Marker colour: green"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MarkerGreen)),
                    "Green channel, 0 to 255."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MarkerBlue)),
                    "Marker colour: blue"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MarkerBlue)),
                    "Blue channel, 0 to 255."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.MarkerOpacity)),
                    "Marker opacity"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.MarkerOpacity)),
                    "How solid the ring is drawn. The fill inside the ring is always fainter than " +
                    "the outline."
                },

                // ---- hotels
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.EnableHotelEfficiencyFloor)),
                    "Hotels keep running when out of stock"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.EnableHotelEfficiencyFloor)),
                    "The base game treats an empty larder as all or nothing: a hotel with no food " +
                    "drops to 0% efficiency, serves nobody and earns nothing, while still paying " +
                    "its staff. It cannot recover, because it needs income to buy the supplies " +
                    "that would restore it.\n\n" +
                    "This softens the penalty so a hotel runs short-staffed instead of shutting " +
                    "down, and can trade its way back. Only affects hotels, and only the lack of " +
                    "resources penalty."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelEfficiencyFloor)),
                    "Minimum efficiency when out of stock"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelEfficiencyFloor)),
                    "The worst a hotel's efficiency falls to when it has no supplies. The base " +
                    "game uses 0%. At 50% it runs at half capacity until deliveries resume."
                },
                {
                    m_Setting.GetOptionLabelLocaleID(nameof(TourismOverhaulSetting.HotelRoomMultiplier)),
                    "Hotel room multiplier"
                },
                {
                    m_Setting.GetOptionDescLocaleID(nameof(TourismOverhaulSetting.HotelRoomMultiplier)),
                    "Rooms per hotel, as a multiple of the normal count. Lowering this evicts guests " +
                    "who no longer fit, exactly as the game does when a hotel is downgraded."
                }
            };
        }

        public void Unload()
        {
        }
    }
}
