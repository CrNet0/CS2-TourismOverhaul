# CS2 Tourism Overhaul

A Cities: Skylines II code mod that repairs the tourism simulation.

You can max out city attractiveness and still see almost no visitors. This mod fixes the causes —
all of which were found by decompiling and tracing the installed game's own assemblies, not by
guesswork. The full trace, with the file and line behind every finding, is in
[docs/TOURISM-DIAGNOSIS.md](docs/TOURISM-DIAGNOSIS.md). Read that first; the fixes only make sense
against the defects.

## What it fixes

| # | Defect | System |
|---|---|---|
| A | 80% of tourist arrivals discarded when the city has no air or sea connection | `TouristRoutingSystem` |
| A2 | No capacity awareness — a saturated entrance keeps its full share, and arrivals that can't move on are deleted | `TouristRoutingSystem` |
| B | Tourist target is a flat ~1,500 regardless of city size | `TouristDemandSystem` |
| C | Length of stay declared, serialized, and never implemented | `TouristStaySystem` |
| D | Panel reports ~8x the achievable figure; count omits tourists in transit | `TouristDemandSystem` |
| E | Hotels cannot be zoned for — they appear at random inside mixed commercial groups | `HotelZoneSystem` |
| F | Lodging demand is measured against raw room capacity, so adding rooms suppresses hotel construction | `TouristEconomySystem` |
| G | Tourist target search fails from where arrivals stand, evicting them as `TouristNoTarget` | `TouristTargetSearchSystem` |
| H | Hotel rooms are never released, so availability decays permanently | `HotelRoomReclaimSystem` |
| I | Tourists never shop — needs come from household stock they do not have | `TouristShoppingSystem` |
| J | Ordinary buildings contribute no attractiveness, so historic districts draw nobody | `HistoricAttractivenessSystem` |
| K | Game 1.7 gives most parks and landmarks a 15-visitor capacity, so popular attractions are permanently "Too crowded" | `VisitorCapacitySystem` |

Plus optional extras: a hotel room multiplier (`HotelCapacitySystem`), resident holidays
(`ResidentTravelSystem`), three new Tourism info view rows (`TourismPanelUISystem` + the `ui`
module), and a coloured tourist marker (`TouristMarkerRenderSystem`).

### A — Arrival routing (the big one)

`DemandPrefab.m_TouristOCSpawnParameters` is `(road .1, train .1, air .5, ship .3)`.
`BuildingUtils.GetRandomOutsideConnectionByParameters` makes **one** roll for a transfer type and
filters outside connections to exactly that type. No match means `false`, with no fallback and no
retry — but `TouristSpawnSystem` creates the household anyway, without `CurrentBuilding`.
`HouseholdInitializeSystem`'s query *requires* `CurrentBuilding` to give a household citizens, so
it never gets any people and is later destroyed as `TouristNoTarget`.

A city with no airport and no harbour converts 80% of its tourist arrivals into dead entities and
wasted pathfinding requests — about 13,000 per in-game day.

That this is an oversight rather than a design choice is strongly supported by the *departure*
path in the same utility class: `CitizenBehaviorSystem.GoToOutsideConnection` uses a combined flag
mask **and** an explicit fallback to any connection at all. Both safeguards, both absent from the
arrival path.

**A connection counts only while something serves it.** A connection's prefab declares its
transfer types whether or not anything uses them, so a map-edge air marker is "an air connection"
in a city with no airport. A visitor set down there can never get in: the marker has no lane near
it, the hotel search has nowhere to start, and the visitor's own trips cannot leave. So
`ArrivalConnections` counts air, sea and rail only while a passenger line reaches one of the
connection's stops — the `ConnectedRoute` walk `BuildingUtils.GetNumberOfConnectedLines` makes —
and road always. The split, the spawner and the arrival panel all use that, so a map with markers
but no airport or docks sends those arrivals by the modes the player built, and a rail line that
serves one of three rail connections takes all the rail arrivals rather than a third of them.

**Arrivals are booked, not searched for.** `TouristTargetSearchSystem` fixed the native search's
zero origin radius, but the search still failed from where arrivals stand — measured at 0 found in
several thousand from a rail line's city station, about one in five from a road connection, with
valid hotels holding 2,520 free rooms. `TouristRebookSystem` had been booking every arrival before
the search answered, which is why that never showed, and the visitors it booked reached their rooms
by their own trips along the line. So an arrival at a served connection is booked into the hotel
nearest where it enters the city — the line's city stop, or the road connection itself — and makes
the journey by the game's own trip routing, transfers and all. The route search remains for when
no room is free, and the rebooking pass now handles only guests already in the city whose hotel
closed.

### A2 — Congestion

`OutsideConnectionData` carries only `m_Type` and `m_Remoteness`; there is no capacity concept
anywhere in the arrival path. `TouristRoutingSystem` measures tourists still waiting at each
connection without a destination — exactly the ones about to be deleted — and damps that route's
share with `1 / (1 + backlog / sensitivity)`, renormalising the rest. Asymptotic, so a busy route
recovers rather than being abandoned. Backlog is counted per connection, so three airports absorb
three times the traffic before air is throttled.

### A3 — Park crowding

Before game 1.7, `CitizenPathfindSetup.SetupLeisureTargetJob` offered every park at cost 0 however
packed it was, and one lawn was measured holding 1,487 cims; the mod closed full parks by removing
their `LeisureProvider` tag. Game 1.7 gives every park a visitor capacity (`VisitLocationData`) and
a `LocationVisitor` buffer, and the leisure search now adds a capacity penalty and rejects parks
past a hard cap. It also reads the tag for leisure-district statistics and the park's info panel,
so the mod no longer removes it.

That capacity falls back to `LeisureConfigData.m_DefaultVisitorCapacity` (15) for any prefab that
authors none, which is sized for base-game tourism. At this mod's arrival rates a popular
attraction was seen at 213 / 15, permanently "Too crowded". Occupancy also lowers each visit's value
through `m_OccupancyValueCurve`. `VisitorCapacitySystem` multiplies `VisitLocationData.m_Capacity` on
building and extension prefabs by **Attraction and park visitor capacity** (default ×10). It skips
commercial leisure companies, whose capacity comes from `VisitLocationPerCellData` and also sets
their price per visit, and amusement rides.

The mod no longer keeps a park limit of its own: a park is full when the game's own visitor list
reaches its (scaled) capacity. Inside a park, `ParkVisitorSpreadSystem` lets visitors on an
over-full lawn re-roll their spot with the native re-path, and leaves anyone queued for a ride.

Tourists also reach parks through `Attractions` leisure (30% of their rolls,
`SelectLeisureType:524-527`), which scores every building with an `AttractivenessProvider` by
attractiveness and never looks at `LeisureProvider`. `AttractionCrowdingSystem` covers that route:
it damps each attraction by the game's own count against its capacity, through the game's
occupancy curve (`LeisureConfigData`), drops one at the hard cap to a 10% floor, and applies the
factor in a Burst job ordered after the game's `AttractionSystem`, which rewrites every value every
256 frames. The same job applies the historic-building bonus, which would otherwise be overwritten. The 1.7 attraction search still has no capacity term of its
own, so this route remains the mod's.

Damping alone cannot close a place, because the search weighs appeal against travel.
`AttractionCapacitySystem` runs just before `TripNeededSystem`, at its interval, and checks each
answered `VisitAttractions` search. An attraction with room has places held for the party. A full one
is refused and the party's `CoordinatedMeeting` is given another attraction with room, at odds of
appeal and nearness, or ended when there is none. The same check moves on a party whose search
answered with the building it is already in: `TripNeededSystem` drops that trip without giving the
meeting a target, so the household searched again from the same park. The count covers visitors
present and on the way.

Deciding who is standing in a park is a lane fact (`CreatureLaneFlags.Hangaround | EndReached`):
`ResidentFlags.Arrived` is never set for group members, and `Divert` is removed on arrival.

### B — Demand

`TourismSystem.GetTargetTourists` returns `attractiveness * 15` below 100, and the logistic in
`TourismSystem` caps attractiveness at 100 — a flat 1,500 for every city. Above 100 it grows as
`100 * log10`, so doubling attractiveness buys 200 more tourists.

`TouristDemandSystem` tops arrivals up toward a population-scaled target. It does not disable the
native spawner; it creates additional households with the same archetype, flags and connection
selection, and resolves the connection *before* creating the entity so it can never produce the
zombie households from defect A.

### C — Length of stay

`TouristHousehold.m_LeavingTime` is written as `0`, serialized, and never read.
`TourismSystem.GetTouristRandomStay()` returns one in-game day and is never called. Both are
unfinished stubs. `TouristStaySystem` implements the mechanic using the existing field, so no new
saved state is introduced, and only manages tourists holding a hotel room — day-trippers stay with
the native `TouristLeaveSystem`.

### D — Reporting

`m_AverageTourists = 12500 * probability`, against a target that never exceeds 1,500. And
`CountHouseholdDataSystem` only counts tourist households holding a `Target`, hiding every tourist
in transit. `TouristDemandSystem` writes its own census into `m_CurrentTourists` right after the
game's `TourismSystem` runs; the native `m_AverageTourists` is not read anywhere in 1.7.

### E — Hotel and motel zones

The game ships 80 lodging-only building prefabs (`EU_`/`NA_CommercialHotel01` and `Motel01`, every
level and lot size), each overriding `m_AllowedSold` to `Lodging` alone. They are real hotel assets,
but they sit inside the ordinary commercial spawn groups — 20 among 55-120 general buildings in each
of zone types 4, 7, 35 and 36 — so zoning commercial produces a hotel roughly one time in four,
wherever the game feels like putting it. There is no vanilla way to ask for one.

`HotelZoneSystem` adds commercial zones for **Hotels** and **Motels** and moves those prefabs into
them. Hotels stop appearing in ordinary commercial zones, which is the point: they appear where you
zone for them.

There is one pair per theme — European and North American — as the game's own zones are split. A
zone prefab declares its theme with a `ThemeObject`, whose `ObjectRequirementElement` is what
`ToolbarUISystem.BindAssets` filters the zoning menu on, so each pair appears under its own theme
beside the stock zones, and `EU_`/`NA_` assets go to the zone of their own theme. A lodging asset
from any other theme is left in the commercial zone it shipped in, since it has no zone to go to.

**Hotel Skyscrapers** (`HotelZoneSystem.Towers.cs`). The game has no high-rise hotel buildings: its
towers with rooftop pools and hotel signs are ordinary high-density commercial buildings that a
lodging company happens to rent. Each theme gets a third zone holding hotel-only copies
(`PrefabBase.Clone`, lodging-only `BuildingProperties`) of every `EU_`/`NA_CommercialHigh` family
whose tallest member is at least 30 m, all five levels, so towers grow and level up. The originals
stay in commercial. The zones are created after the hotel and motel zones and take their height
range from the game's high-density commercial zone.

**The Hotels & Motels asset pack** ([mod 161373](https://mods.paradoxplaza.com/mods/161373/Windows))
is code-free and ships its own Hotels and Motels zones per
theme (`HotelsAndMotels Hotels EU` and so on), with 500 buildings in them. When those zones are
loaded, they become the lodging zones here: the vanilla hotels and motels move into them and the
toolbar shows one set. This mod's own zones are still created, without a `UIObject` so they have no
toolbar entry, because a save painted with them must still resolve; `MigrateOwnCellsToPack` moves
those cells onto the pack's zones at load. The pack's zone heights were computed by the game from
its own buildings, so they are widened to fit the vanilla ones rather than overwritten. The pack's
buildings are recognised by a theme suffix (`HMCommercialHotel01_L1_4x4_EU`) as well as the vanilla
prefix.

Getting this right meant satisfying three constraints that are easy to miss (findings 9, 10 and 12
in the diagnosis):

- Zone membership lives in **two** fields. `BuildingSpawnGroupData` controls what may be built where;
  `SpawnableBuildingData.m_ZonePrefab` controls where a building may stand. Setting only the first
  makes hotels spawn and then condemn instantly, because `ZoneCheckSystem` judges them against the
  zone they still claim.
- The repoint must finish **before the simulation's first tick**. `CondemnedBuildingSystem` deletes a
  quarter of all condemned buildings every 64 frames, so a late repoint isn't a race — it's a
  guaranteed demolition.
- A new zone starts with an empty height range and an unassigned index. Index 0 means
  `ZoneType.None`, not "zone zero", and reading it early silently assigns every building to no zone.

**Save compatibility:** zone cells store a `ushort` index, and the save records which zone prefab
each index belonged to; on load `ResolvePrefabsSystem` (`FillZoneTypeArrayJob`, `FixZoneTypeJob`)
maps them onto the current indices by prefab. So zoning follows its zone across mod-list changes,
and resolves to nothing if the zone's prefab is gone, which is what removing the mod does to hotel
zoning. That's inherent to any custom zone, not specific to this mod. Zoning painted before the
themes were split named the single pre-split zones, which the European zones inherit, so a North
American city has its lodging cells moved to its own theme once, only while it has none of its own.

### F — Lodging demand versus room capacity

`CommercialDemandSystem` raises lodging demand only when
`currentTourists * m_HotelRoomPercentRequirement > m_Lodging.y` (`:187`), and `m_Lodging.y` is raw
`LodgingProvider` capacity. The shipped requirement is 0.5, so the city only ever wants rooms for
half its tourists.

This also makes the hotel room multiplier self-defeating: tripling capacity triples apparent supply,
demand falls to zero, and `ZoneSpawnSystem:319` then rejects every hotel prefab because
`EvaluateDemandAndAvailability` returns 0 against a `m_MinDemand` of 1. `TouristEconomySystem` scales
the requirement by the same multiplier, so the setting changes how many guests a hotel holds without
also claiming the city is oversupplied.

The requirement is set per party: **Rooms wanted per travelling party** (1.2) divided by the measured
party size (about 2.3), because the game multiplies tourist *citizens* by it and compares against
*rooms*, and a room takes a whole party. With 1.2 the game builds hotels only while occupancy is
above about 83%, so the tourist target must be able to fill the rooms. Its bed ceiling in
`TouristDemandSystem.ComputeTarget` therefore counts beds as people (rooms x party size). Counting
rooms held occupancy near 61% and no hotel was ever built again once a city had one (1.9.1-1.10.0).

The measured party size overstates how many people share a room: it is counted over every tourist
household, and one city ran 1.6 people per occupied room against a measured 2.3, so the per-party
requirement asked for about 30% too few rooms and read "hotels will spawn: NO" at 98.5% occupancy.
Once rooms are at least 85% full, the requirement is raised just enough for the game's test to
pass, and it drops back as soon as a new hotel brings occupancy under the threshold. Occupancy is
the mod's own count (`TouristDemandSystem.RoomsOccupied` / `RoomsTotal`, at most 256 frames old):
the game's `Tourism.m_Lodging` is refreshed by `TourismSystem` only every 32768 frames and lagged
20 points behind in testing. 85% because hotels never quite fill: parties check out and in
continuously, and a city sat at 82-92% for twenty minutes without crossing 2.0.0's 92%. 2.0.0 also
required tourists below `IntrinsicTarget`, against the 1.9.1
runaway, but rooms draw visitors by design, so an attractive city sat above it permanently and
never built again with its hotels 95% full. Growth is bounded instead by the room draw scaling with
attractiveness, and by Maximum tourists.

### F2 — Shop capacity and commercial demand

`LeisurePricingSystem` makes leisure visits affordable by scaling what a visit consumes, and also
raises leisure venues' maximum service stock. Up to 2.0.1 it did the second to **every** commercial
company, ordinary shops included, and that turned out to distort how the game builds commercial.
`CommercialDemandSystem:184` wants more of a resource while unsold stock is under 45% of capacity —
`10 × (45 − 100 × stock / capacity)`, summed over companies by `CountCompanyDataSystem:360-361` from
each one's `m_MaxService`. With every shop's capacity counted four times over, the game kept building
until shops held about 1.8 times their real capacity in unsold stock, while the same inflated maximum
hid the "not enough customers" flag (above 90%, `ServiceCompanySystem:169`) and kept the price near its
1.3 ceiling (`lerp(0.7, 1.3, 1 − stock / max)`).

2.0.2 restored ordinary shops' real capacity, and cities grown that way woke up with a fifth or more of
their shops flagged and selling at the 0.7 floor. `ShopRecoverySystem` eases them out: when a city loads
with at least 10% of its ordinary shops over the flag (a healthy city measured 1%), unsold stock is
capped for ten in-game days at a ceiling that rises from half of capacity to all of it. At half the
price is near its neutral 1.0 and the flag is off, and because half is above the game's 45% line,
commercial demand stays at zero, so the excess shops close as they fail to sell instead of every shop
sitting at the floor at once. It runs at most once per city, with its progress saved.

## Tourist demand

A seventh demand bar, in the Demand page and the toolbar stack. `TouristDemandUISystem` mirrors
`CityInfoUISystem`: it publishes a 0–1 float advanced every frame with the native
`AdvanceSmoothDemand` constants (`CityInfoUISystem.cs:225-228` — note it falls five times faster
than it rises), and a factor array refreshed on a 256-tick `UIUpdateState`, capped at five and
sorted by absolute weight as `FactorInfo.CompareTo` does.

The figure is the game's own building demand for Lodging, the same kind of number the native bars
show: `CityInfoUISystem` feeds each bar its system's building demand (`CommercialDemandSystem.
buildingDemand`, the residential low/medium/high values), and `ZoneSpawnSystem` builds while that is
above zero. For hotels it checks `CommercialDemandSystem.GetBuildingDemands()[Lodging]` against
`m_MinDemand` for every lodging prefab (`:318-319`), so that per-resource value is what the tourist
bar shows (`LodgingOutlook.BuildingDemand`). It already includes the rooms test (`:187`), taxes, and
the rule that empty hotel buildings are re-let before new ones go up. While the bar shows, hotels
and motels are being built or reopened; when it is empty, none will be. The diagnostics line prints
the same value beside the rooms test.

The mod's part is to make that demand appear when it should: section F raises the room requirement
once hotels are 85% full, and the bar follows. Earlier versions drew the bar from the mod's own
estimates instead (unmet appetite, then appetite less free rooms, then occupancy), and each
disagreed with the game in a common city: high with half the rooms empty, zero with the hotels 95%
full, 99% for twenty minutes with nothing built. The appetite still leads the factor list.

Nothing is drawn by the mod. Tourism is registered as a seventh member of the game's `DemandType`
enum with entries in `demandColors` and `demandIcons`, and the native `DemandSection` and
`DemandBars` render it — the latter takes its bars as an `items` prop, so one appended entry is the
whole toolbar integration. `docs/DEMAND-UI-PLAN.md` has the full trace.

Two strings the game does not supply for an unregistered type — the section title and the detail
pane text — are written into the elements it renders empty. See `docs/SESSION-NOTES.md`.

## Cruise line

A `TransportLinePrefab` created at runtime from the passenger ship line, appearing in the ship tab.
Drawn from a sea outside connection to a harbour, one per city — `Game.Prefabs.Locked` is toggled on
the prefab so the tool disappears while a line exists.

The line runs its own **Cruise Ship**, a `PrefabBase.Clone` of the largest stock passenger ship with
its capacity set from the **Cruise ship passengers** setting. The stock ship's capacity is authored on
a prefab every ordinary ferry line shares, so it could not be changed for the cruise line alone. The
route names the copy as its vehicle model, which `TransportLineSystem.CheckVehicles` enforces; the
model is only switched between voyages, so no shore party is stranded. The copy requires a theme the
city is not using, so ordinary ferry lines never select it, and it drops the stock ship's
`ObsoleteIdentifiers` so the two prefabs do not claim the same old names.

**No body is moved by hand.** Three attempts to place bodies directly all failed, each more loudly
than the last, and the rule they establish is in `docs/SESSION-NOTES.md`: bodies and routes belong to
the game, and a mod's job is to give citizens reasons. So the cycle is built out of the game's own
mechanisms — `LodgingSeeker` to earn a destination, `TripNeeded` to earn a body and a journey,
`MovingAway` to leave.

The two stops are deliberately priced against each other through
`PathUtils.GetTransportStopSpecification`. The map edge is held maximally attractive so the
complement chooses the ship; the pier is priced out so the city's commuters do not fill a vessel that
sits with its doors open for hours, and opened again for the whole window in which any party of the
call may be walking back. `WaitingPassengers` is self-healing and safe to write; `m_ComfortFactor` is
authored data and is not. Writing the figure is not enough on its own: the game rebuilds a stop's
average from its history and tags the waypoint `PathfindUpdated` only when that rebuild changes the
value, and the pathfinder reads the cost only after such a tag, so the mod writes a history that
reproduces the figure and tags the waypoint itself.

The return is the hard half, and it is built out of three parts that each failed alone. A party is
given one ordinary trip to the ship's sea connection, so the legs come out as walk, wait, board. The
recall is re-asserted periodically for parties that have wandered off, but never for one already
walking back or waiting on a route — restarting those meant only the parties that finished inside one
refresh ever reached the ship. A party held by a `TravelPurpose` is recalled even so, because
`TripNeededSystem` excludes those citizens from its query entirely and their queued journey cannot
start until the purpose comes off.

Last call starts 4.5 h x ln(1 + stay / 4 h) before sailing, so it scales with the shore leave without
growing out of hand on a long one. A recalled citizen already walking somewhere is turned round on the
spot with a `ResetTrip` event, the game's own way of re-targeting a body. A citizen whose body the game
deleted without giving it a building (no path home, in `ResidentAISystem`) can never start a trip,
because `TripNeededSystem` only serves citizens with a `CurrentBuilding`. The recall gives it back the
last building it was seen in, so it is seen walking out of that shop or attraction to the ship; if it
goes missing a second time, it is given the harbour terminal instead. Only the bodiless citizen is
placed. No body is moved.

The vessel is held at the quay by `PublicTransport.m_DepartureFrame`, which `StopBoarding` honours
only while the stop's `BoardingVehicle` names it — a field the game blanks after a load and on
unrelated waypoint changes, so the mod puts its claim back rather than letting the ship sail. If
shore leave ends with passengers still out, the call is extended in steps while they are still coming
back, at most one in-game hour past the scheduled departure. The ship sails early once the whole
shore party is back, or once it is physically full after last call; at the map edge it sails as soon
as the setting's worth of visitors is aboard. A party that reaches the sea connection by some other line leaves the city there: it can never
board, so it is released rather than counted ashore and waited for. Giving the cruise line a sea
connection no other line serves is what makes every passenger come back to the ship itself.

Passengers ashore are anchored to the terminal by a zero-price `LodgingProvider` and an empty
`Renter` buffer. The game checks that the household is in that buffer
(`TouristHouseholdBehaviorSystem:82-89`) and clears the anchor every 1024 frames when it is not; the
shore sweep restores it within 64. The buffer stays empty because a building's utility demand follows
its renters.

Almost none of this runs on the simulation thread. The shore-party sweep (`ShorePartyJob`) and
everything that reads or writes the game's vehicle and stop data (`VesselJob`) are Burst jobs scheduled
after the creature and vehicle jobs that write what they read. The main thread keeps only the
decisions that log, spawn tourists or open and close a call, made from the jobs' last observations.

## Translations

Labels are translated into all eleven other locales the game ships with. `Translations.cs` holds one
positional string array per locale against a shared key list built from `nameof(...)`, so a key
cannot drift from the property it names. Three key shapes share the table: `#` prefixes a settings
group, `@` an info-panel row, and a bare name a settings label.

`LocaleOverlay` merges English first and the locale on top, so an absent or blank entry falls back
to readable English rather than a blank label. The panel rows do the same on the frontend side,
passing their English text as the `translate()` fallback. Both properties make a translation additive
and safe to contribute a few strings at a time.

The long settings descriptions stay in English deliberately — they are paragraphs of simulation
vocabulary, and a confidently wrong description is worse than an English one because the player
cannot tell that it is wrong. Pull requests from native speakers are welcome, for those as well.

## Design constraints

- No Harmony patches, no reflection.
- Native shopping trips, pathfinding, outside connections, hotels, costs and vehicles used as-is.
- Safe to add to and remove from an existing save.
- Everything is individually toggleable; everything is off or at vanilla values by default except
  the arrival fixes and leisure pricing (below).

The second exception is `LeisureCostPercent`, which ships at 20% rather than vanilla 100%. Measured
in a live city, non-lodging spending ran at ~24,000 per household per in-game day against a budget
allowing 1,050, so wallets emptied in under an in-game day and visitors were evicted as
`TouristNoMoney` in waves long before their stay elapsed. At vanilla pricing the length-of-stay
mechanic cannot express itself, so a vanilla default would ship a feature that does not work. The
slider returns it to 100% for anyone who wants the base game's economics.

Since game 1.7 the lever is `LeisureConfigData.m_BreakEvenOccupancy`. A visit takes production per
day ÷ (visitor capacity × break-even occupancy), spread over the day
(`LeisureUtils.TryGetServiceUsePerDay`), so dividing that one value by the cost factor scales every
visit's charge by exactly that factor. Up to 1.6 the lever was `ServiceCompanyData.m_ServiceConsuming`,
which 1.7 no longer reads. Note `EconomyUtils:548-551` clamps the
surge multiplier to `[0.7, 1.3]`, so venue capacity can never move a price more than ±30% and is not
a pricing lever despite looking like one.

One deliberate exception: the optional hotel room multiplier replaces `LodgingProviderSystem` with
a copy that applies the multiplier. Room count is computed inside a Burst job from values that also
drive rent (`PropertyUtils.cs:399`) and workplace capacity (`BuildingUtils.cs:834`), so no lighter
lever exists. Turning the setting off restores the native system at runtime. See the header comment
in `HotelCapacitySystem.cs` for the maintenance risk.

## Building

Requires the in-game Modding Toolchain (Options → Modding), which sets the `CSII_*` environment
variables the project reads. Windows only — targets `net48` and runs `ModPostProcessor.exe`.

```powershell
# managed half
dotnet build .\TourismOverhaul\TourismOverhaul.csproj -c Release

# UI half — see ui/README.md for first-time setup
cd ui
npm run build
```

Both halves deploy into the same folder, and the toolchain's stock `DeployWIP` target wipes it
before copying. `TourismOverhaul.csproj` overrides that target so the two don't delete each other —
see the comment there before changing it.

## Publishing

See [PUBLISHING.md](PUBLISHING.md).

## Repository layout

```
TourismOverhaul/          managed mod (net48)
  Systems/                one file per fix
  Components/             saved per-city state (cruise voyages, ledger, hotel welcome)
  Properties/             publish configuration, thumbnail
ui/                       frontend module (.mjs) for the Tourism info view rows
  src/images/             zone toolbar icons, emitted to coui://ui-mods/images/
docs/TOURISM-DIAGNOSIS.md full technical trace of every defect
CHANGELOG.md              release history
```

The two zone icons are authored to the game's own conventions — 32x32, a 2:1 isometric plate, and
the stock zone palette read out of `ZoneCommercialLow.svg`. They reach the game through webpack's
`asset/resource` rule, which emits them under `publicPath: coui://ui-mods/`; `HotelZoneSystem` puts
that URL on the zone prefab's `UIObject` and falls back to the template zone's stock icon if the
file is missing, so a skipped UI build degrades to a plain tile rather than a blank one.
