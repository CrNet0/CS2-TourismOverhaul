# Working notes

Findings and decisions that are expensive to rediscover. Everything here was established by reading
the decompiled game or by measurement in a live city; nothing is assumed.

## UI-phase systems ignore `GetUpdateInterval`

`UIUpdateSystem` calls `UpdateSystem.Update(SystemUpdatePhase.UIUpdate)`, and that path has no
interval check, so a UI system returning 512 from `GetUpdateInterval` still runs every frame. The
tourism panel did a full rebuild 60 times a second for this reason. Native UI systems throttle
themselves with `UIUpdateState.Create(World, frames)` and `m_UpdateState.Advance()`; the mod's UI
systems now do the same.

## Anything written to `AttractivenessProvider` is gone within 256 frames

`AttractionSystem` rewrites `m_Attractiveness` on every building with an `UpdateFrame` every 256
frames, from the prefab and its modifiers. A value written once — the historic bonus was — lasts
until the next pass and then reads 0. Anything the mod wants there has to be reapplied after that
system each time, which is why the historic bonus now rides in `AttractionCrowdingSystem`'s apply
job, ordered `UpdateAfter<AttractionSystem>`.

## 1.7's visitor list has one way in and many ways out

The visitor figure, "Too crowded" icon, visit occupancy and leisure-search capacity penalty all read
the building's `LocationVisitor` buffer (`LeisureUtils.CountPresent`). The only game code that adds
to it is `CitizenTravelPurposeSystem.SetPresentVisitor`, when a citizen arrives with
`TravelPurpose.Leisure`; the same pass then removes the `TravelPurpose`. Removal goes through
`VisitorLeftEvent` from every leaving path, gated on `CurrentVisit` being enabled.

Two consequences made busy parks read 0:

- `VisitAttractions` arrivals only get `Arrived` cleared and are never listed. Under this mod most
  park visitors are tourists on that trip.
- A settled visitor given a new path runs `CheckPath` → `FindDivertTargets`. A household need sends
  it to a shop next to the route through `SetDivert`, which sees `ResidentFlags.Arrived`, raises
  `VisitorLeftEvent` and removes `CurrentBuilding`. `ReachTarget` restores `CurrentBuilding` on the
  way back, but the `Leisure` purpose is already spent, so the citizen is never listed again.
  `ParkVisitorSpreadSystem.Relocate` takes this path far more often than the native re-roll.

`VisitorRegistrationSystem` restores the game's own invariant: a citizen is listed exactly when
`CurrentVisit` is enabled and `CurrentBuilding` names the building (`LocationVisitorMismatchSystem`).
It never removes anyone; the native leaving paths do that.

Ride queues: onboarding picks visitors whose `HumanCurrentLane.m_QueueEntity` is set
(`AmusementRideOnboardingUtils.FindClosestEligibleVisitor`), and `CheckPath` clears it. The park
spread must never re-path a visitor in a queue or targeting a building with a `RideVisitors` buffer.

## Frame zero is a real frame, so it cannot mean "not yet"

Cruise passengers loaded at the map edge have no port and no shore leave until the ship docks, so
`CruisePassenger.m_ReboardFrame` was left at zero and filled in on arrival. The shore-side sweep
tests `frame >= m_ReboardFrame`, and every frame is `>= 0` — so an entire inbound complement was
judged overdue the instant it was created:

```
19:12:39,909  Cruise loading at outside connection … created 888 parties
19:12:40,038  Cruise sailing from outside connection with 0 aboard.
19:12:40,040  Cruise shore leave: 0 parties recalled, 888 sailed.
```

Eight hundred and eighty-eight parties moved away a tenth of a second after being created, before a
single one had citizens to put aboard — which then made the ship look like it had failed to load,
sending two rounds of investigation at the loading code, which was working.

The sentinel has to be a field that has no valid zero. Here that is `m_Terminal`, which is
`Entity.Null` until a port is chosen, and every shore-side check now tests that instead. The skill
lists this trap in the abstract — "defaults that are also valid values"; this is what it costs.

## Route state is split between the waypoint and the stop

A transport line has two parallel entities per port of call and it matters which one holds what:

- The **waypoint** belongs to the route. It carries `Connected`, `VehicleTiming`, and
  `WaitingPassengers` when the line is a passenger line (`TransportLinePrefab:73-90`).
- The **stop** belongs to the building. It carries `BoardingVehicle`, `TransportStop` and
  `ConnectedRoute` (`Game.Prefabs/TransportStop.cs:52-86`).

`Connected.m_Connected` is the hop from the first to the second, and the game always makes it before
reading boarding state — `TransportBoardingHelpers` writes through `data.m_Stop` (`:369`), and
`StopBoarding` resolves `Connected` before looking up `BoardingVehicle` (`:797`).

Testing `BoardingVehicle` on the waypoint therefore matches nothing, on every route, forever — and
it fails silently, because the natural shape of the code is a loop that simply never finds its
match. The symptom was a cruise ship that never waited and never landed anybody, which reads like a
scheduling problem rather than a wrong-entity problem.

This is the same trap the notes already record for citizens: a missing component reads identically
to a behaviour that never fires. Confirm which entity carries a component before concluding the
behaviour does not happen.

## `m_StopDuration` is a line's planning figure, not a dwell instruction

It is the obvious-looking way to make a vehicle wait somewhere. It is not one, and using it that way
breaks two things at once.

`TransportLineSystem:470` sums it over the line's waypoints into `stableDuration`, and `:189` turns
that into the fleet size via `CalculateVehicleCount` (`:906-909`):

```csharp
stableDuration += prefabLineData.m_StopDuration;          // :470, per waypoint
int num2 = CalculateVehicleCount(value, stableDuration);  // :189
// :908 — max(1, round(lineDuration / max(1, vehicleInterval)))
```

So setting it to a twelve-hour shore leave told the game the cruise line needed **thirty vessels**.
And because it belongs to the *line* rather than to a stop, the ship also waited twelve hours at the
outside connection — the one place it must not.

Both symptoms, one cause. The lever for parking one vehicle at one stop is that vehicle's own
`PublicTransport.m_DepartureFrame`, applied only where you want it.

Two related facts worth keeping:

- **The fleet size can be pinned at one** by making `m_DefaultVehicleInterval` far larger than any
  plausible `stableDuration`. The division rounds to zero and the `max(1, …)` floor does the rest.
- **The boarding window can be sixty frames.** `TransportBoardingHelpers:368` gives a vessel that was
  not already `EnRoute` a departure at `frame + 60`. Anything that means to extend a dwell has to
  write inside that window, which rules out update intervals of a few hundred frames.

## `m_AccessConnectionType = None` does not exclude locals, it removes passenger transport

It was set to `None` on the cruise line to stop the city's own commuters filling a ship that sits at
the quay with its doors open for twelve in-game hours. It does stop them. It also stops everyone
else, permanently, everywhere on the line:

- `TransportLinePrefab:75` gates whether the **waypoint archetype gets `WaitingPassengers`** on this
  field. No queue is ever built.
- `TransportStop:71` does the same for the stop archetype.
- `WaypointConnectionSystem:1203` passes it to `FindLane` to locate the access lane. Without one
  there is no physical way to reach the vessel.

So the line had no passenger machinery at all. `0 / 2,800` on the panel was not "locals excluded",
it was "boarding does not exist here" — and it is why no cohort could ever be carried in or out, in
either direction, by any means.

The related trap is that **citizens have no bodies until they need a trip.** `CurrentTransport` — the
citizen-to-creature link — is added in exactly two places, `TripNeededSystem:1615` and
`ObjectEmergeSystem:341`, and both require a trip in progress. A household created at an outside
connection holds `CurrentBuilding` and no body (`CitizenTravelPurposeSystem:631` shows the two are
alternatives), so hand-boarding it onto a ship fails for every citizen, always — not intermittently.
That is what `BoardCitizen` was doing, and it could never have worked.

Together these say the same thing: **passengers get onto a vehicle by needing to go somewhere.**
There is no shortcut that puts a body on a ship, and the field that lets the game do it properly was
switched off.

## The selected-info panel builds its sections from bindings, not from module exports

Adding a row to a vehicle's panel took four attempts, three of which registered cleanly through
`moduleRegistry.extend` and were never invoked — no error, no render, nothing. The dump that
explained it:

```
game-ui/game/data-binding/selected-info-bindings.ts
  -> selectedEntity, …, topSections, middleSections, bottomSections, titleSection, …, SectionType
```

The panel assembles its sections from **data C# publishes** and resolves each section's `group`
string — `InfoSectionBase.group`, e.g. `"PublicTransportVehicleSection"` — to a component
internally. Extending `public-transport-vehicle-section.tsx` therefore modifies a module the panel
never reads. So does extending `PanelSpace` from `selected-info-panel.tsx`.

What works is `InfoSection` from
`shared-components/info-section/info-section.tsx`: it is the shared component every section is built
from, so whatever renders a section renders it. The cost is that it renders many times per panel, so
a row appended there needs a guard — a module-level flag claimed during the first section and
cleared on the next microtask covers exactly one render pass.

Two smaller traps from the same hunt:

- **`cs2/ui`'s `InfoRow` renders nothing if handed props it does not expect.** Its shape cannot be
  read from disk, so passing `{left, right, subRow}` is a guess, and a wrong guess is
  indistinguishable from the row not existing. Plain markup with inline styles is uglier and it
  appears.
- **Registration succeeding says nothing about rendering.** Log from inside the component, on value
  *change* rather than once — logging once fires on the first panel opened, which is almost never
  the case being investigated.

## Frame index is not the time of day

`frame % 262144` looks like it should give the clock time and does not. `TimeSystem.GetTicks:89-91`
counts from `TimeData.m_FirstFrame` and adds the map's authored time and date offsets before taking
the remainder, so a raw frame index is out by a constant that depends on when the city was founded —
wrong in every save, by a different amount in each.

Work from the delta instead: ticks advance one per frame, so `TimeSystem.normalizedTime` plus
`(target - now) / 262144` is exact, with the offsets already applied. Floor the hours and minutes to
match `GetCurrentDateTime:191-192` rather than rounding, or the figure sits a minute ahead of the
clock in the corner.

## What a stop actually costs, and the one thing that is not a cost

`PathUtils.GetTransportStopSpecification:1527-1568` builds the whole of a stop's contribution to a
path, and it is worth knowing every term because four of them are writable and one of them is a trap.

```csharp
m_Flags = EdgeFlags.FreeBackward,                                  // :1531 alighting, always
if ((transportStop.m_Flags & StopFlags.Active) != 0)
    result.m_Flags |= EdgeFlags.Forward;                           // :1537 boarding, gated
if ((transportStop.m_Flags & StopFlags.AllowEnter) != 0)
    result.m_Flags |= EdgeFlags.AllowEnter;                        // :1541
float num = math.max(transportLine.m_VehicleInterval * 0.5f,
                     (int)waitingPassengers.m_AverageWaitingTime)
            - stopDuration;
m_StartingCost.m_Value.x += num;                                   // :1562 time
m_StartingCost.m_Value.z *= (int)transportLine.m_TicketPrice;      // :1564 money
m_StartingCost.m_Value.w *= 1f - transportStop.m_ComfortFactor;    // :1565 comfort
```

**To make a stop attractive:** `Active` and `AllowEnter` set, `m_AverageWaitingTime` at 0 so the time
term falls back to the vehicle interval alone, and `m_ComfortFactor` at 1 so the comfort axis is
multiplied out entirely. Used on the cruise line's map-edge stop.

**To make one unattractive:** raise `m_AverageWaitingTime` — it is a `ushort`, so 60000 is available
and dwarfs the interval's contribution — and set `m_ComfortFactor` strongly *negative*, which inverts
`1 - factor` from a discount into a multiplier. Two axes, so a traveller who weights one lightly is
still deterred. Used on the cruise line's city pier.

**Do not clear `StopFlags.Active` to stop boarding.** It works — the edge loses `EdgeFlags.Forward`
and nobody can board — but `FreeBackward` at `:1531` is not the whole of alighting, and an inactive
stop is not served properly. The measured result was a cruise ship whose shore party rode straight
past the city it had come to visit. Only ever set that flag, never clear it.

Note also that `m_AverageWaitingTime` is self-reinforcing and will fight anything written to it: a
rarely-visited stop accumulates a high average, the high average raises the cost, the cost keeps
travellers away, and nobody boards to bring it down. Measured at 2655 on a cruise stop against 185 at
a city quay on the same line. It has to be held, not set once.

## A destination is not a trip

`Target` on a household does not make anyone walk. `TouristHouseholdBehaviorSystem:59-66` reads it,
finds it names a valid building, and `continue`s — it treats the household as already sorted and
issues nothing. A recall written that way records a destination and starts no journey, which looks
exactly like the shore party ignoring it.

What the game acts on is `TripNeeded`, a buffer on the **citizen**. `TripNeededSystem` walks it,
spawns a body at the citizen's current location and hands it the target (`:1614-1615`). One entry
naming a building produces an ordinary walk across the city.

Three further details, each of which cost a round:

- **`Purpose` matters.** `MovingAway` can be satisfied by *placing* the citizen at the destination
  and marking them `Arrived` (`:1583-1599`) instead of travelling — which reads in game as an entire
  shore party vanishing at once. `Purpose.Leisure` always travels.
- **The departure destination lives on `MovingAway.m_Target`**, read at `CitizenBehaviorSystem:675`.
  `CitizenUtils.HouseholdMoveAway` fills only `m_Reason` (`CitizenUtils.cs:274-280`), so the game
  picks the connection unless the component is written directly.
- **A recall must be re-issued.** A citizen is re-evaluated only on its own `UpdateFrame`, so a
  single write lands on a pass some of them never take part in. Re-issue every update, skipping only
  citizens that hold `CurrentTransport` — that is the one unambiguous marker for "already walking",
  and it is the only state a last call must not interrupt. Testing for an absent `TravelPurpose`
  misses anyone busy doing something; testing for `CurrentBuilding` misses visitors inside
  attractions.

## A tourist's hotel must have a Renter buffer

`TouristHouseholdBehaviorSystem:74`:

```csharp
if (hotel == Entity.Null || !m_RenterBufs.HasBuffer(hotel))
{
    value.m_Hotel = Entity.Null;
}
```

A harbour has no `Renter` buffer, so pointing a cruise passenger's `m_Hotel` at the terminal is undone
on every pass of that system. `KeepOffTheHotels` writes it back each update, so the anchor oscillates
rather than holding, and parties are intermittently re-marked `LodgingSeeker` and set off for a real
hotel.

**Still unfixed.** The two candidate fixes both need care: giving the terminal a `Renter` buffer runs
into the reason `HotelWelcomeSystem` crashed on a harbour in the first place, and excluding cruise
passengers from that system's query means touching a native system's behaviour rather than its data.

## A control loop cannot be faster than its feedback

Two runaways in one session, both from ordering work against a measurement that had not moved yet.

The quayside top-up ordered `target - (aboard + queued)` every update. Both figures only change many
updates after a household is created — citizens, then a destination, then a body, then a walk — so
the shortfall read full every pass: ninety parties every 150ms, indefinitely.

Then the same shape in reverse: ending a load when the quay was empty. The queue drains *between*
batches, because the next batch is still becoming people, so an empty quay means "boarding has caught
up", not "boarding is finished". The vessel left eight seconds into a two-hour dwell.

The rule both violate: **when the lag between acting and observing is long, fix the rate and bound
the duration; do not derive either from the error.** The working version orders a fixed batch per
fixed interval and ends the load on a deadline.

## `ServeDockedShips` is a priority chain, and every branch ends in `continue`

Three separate faults this session were branch-ordering mistakes in that one method, and all three
presented as *silence* rather than an error:

- `SailOnEmpty` fired on every scan while a ship sat alongside, because `StartCall` runs every pass —
  twenty full route dumps in three seconds.
- Making `CruiseManifest` outlive its load meant the manifest branch intercepted the vessel at the
  city quay too, so `StartCall` was never reached: no call, no hold, no log.
- Widening adoption to "whoever the ship carried" let a closing call immediately open a new one from
  tourists who had boarded at the pier during shore leave, so the ship never left.

When adding a branch there, check what it starves below it.

## A vehicle carries what its prefab says, and boarding is capped by it

`CruiseShipCapacity` was a figure this mod invented, and loads were targeted at it. Boarding cannot
honour it. `ResidentAISystem.TryEnterVehicle:3744-3790` is the only way a citizen gets onto a public
transport vehicle, and it goes through:

```csharp
vehicle = TryFindVehicle(ref freeSpaceMap, vehicle, Entity.Null, position, isLeader: true, num, out var distance);
if (vehicle == Entity.Null) return;          // no room, nobody boards
...
int3 value = freeSpaceMap[vehicle];
value.x -= num;
```

The free space comes from `PublicTransportVehicleData.m_PassengerCapacity`, authored on the vehicle
prefab (`Game.Prefabs/PublicTransport.cs:18`, default 30). A load aimed at 2000 on a vessel that
holds a few hundred can never complete: the queue is worked down to the ship's real limit, the target
stays unmet, and the hold runs to its timeout every voyage — which is what every observed load did.

The capacity is now read from the vessel and the setting is a ceiling rather than a target. Raising
the real figure is not available: `m_PassengerCapacity` is on the vehicle prefab, a stock passenger
ship shared with every other line in the city.

Two related facts from the same function, both worth keeping:

- **Boarding is distance-gated.** `:3762` refuses to board a leader whose `distance` exceeds
  `m_MaxBoardingDistance`, recording it in `m_MinWaitingDistance` instead. `StopBoarding:805` then
  reopens the gate to `m_MinWaitingDistance + 1`, so a dwell extends itself one nearest-passenger at
  a time. After `BeginBoarding` sets `m_MinWaitingDistance = float.MaxValue`, the first `StopBoarding`
  pass widens the gate to `float.MaxValue` and it stays there.
- **A passenger mid-entry gives up if the vehicle stops boarding.** `:1088-1094` cancels the entry
  outright unless the citizen is already on the vehicle's own lane.

## "Measure, don't predict" only works if the measurement moves before you measure again

The rule that fixed the passenger count at the quay — count who actually arrived and top up — was
applied to loading at the map edge and produced a runaway:

```
Cruise top-up ... 42 aboard and 0 queued of 2000 wanted, created 95 more parties.
Cruise top-up ... 0 aboard and 0 queued of 2000 wanted, created 98 more parties.
Cruise top-up ... 0 aboard and 0 queued of 2000 wanted, created 91 more parties.
```

Ninety-odd parties every 150ms, forever, because the two things being measured — passengers aboard
and passengers queued — only move after a household has been given citizens, a destination, a body,
and time to walk to the stop. That is many updates. The shortfall therefore reads full every pass
and is ordered again.

The quayside version avoided this by refusing to judge the shortfall while any party still lacked
citizens: *measure only when there is nothing in flight*. That guard is the whole difference, and it
was dropped when the pattern was reused. **A control loop needs a signal that moves when work is
ordered, not when it lands** — otherwise the lag between the two becomes the gain of the loop.

Related: `aboard` fell 42 → 12 → 9 → 0 across those same updates, so passengers were leaving the
vessel while it was held at the map edge. Holding a ship far beyond its scheduled departure does not
accumulate a complement.

## A throwing command-buffer playback corrupts whatever walks chunks next

The single most expensive misdiagnosis in this codebase so far. Symptom:

```
System update error during GameSimulation->TouristStaySystem: NullReferenceException
  at Unity.Entities.ArchetypeChunk.GetNativeArray (EntityTypeHandle entityTypeHandle)
  at TourismOverhaul.Systems.TouristStaySystem.OnUpdate ()
```

— and the same `GetNativeArray` NRE in `CruiseVoyageSystem`, and earlier in
`CruiseDepartureUISystem`. Three systems, three unrelated chunk walks, all correct. The NRE is a
null `Archetype*`, meaning the chunk had been freed under a live chunk array.

**The cause was not in any of them.** `CruiseVoyageSystem.AdoptComplementAshore` ran
`commandBuffer.SetComponent(household, new CurrentBuilding {...})` on every party in an arriving
cohort. `EntityCommandBuffer.SetComponent` on an entity that does not have the component **throws at
playback**, and a playback that throws part way through leaves the world half-applied. With a full
complement that is nine hundred throwing commands in one `EndFrameBarrier` buffer, and the wreckage
lands on whichever system iterates chunks next — which is why the crash appeared to move between
systems and appeared to follow whatever had last been edited.

Two things made it hard:

- **The crash never names its cause.** The stack points at the reader, and the reader is fine.
  Correlate on *timing* instead: it fired the moment a ship began boarding at the pier, which is
  when `StartCall` runs, which is the only thing that queues those commands.
- **A plausible wrong answer was available.** `CountAshoreFor` was genuinely borrowing this system's
  type handles from the UIUpdate phase, which is illegal and was worth fixing — and fixing it
  appeared to work, because the crash simply moved. An explanation that accounts for one of three
  occurrences is not an explanation.

The general rule: **`SetComponent` through a command buffer needs the component to be there at
playback, not at recording time.** Guard with `HasComponent`, or use `AddComponent`, or do not write
it. And when a chunk-iteration NRE appears in a system that has not changed, suspect a barrier
playback rather than the walk.

`CurrentBuilding` was the wrong component regardless. On a household it is the *initialisation
marker*: `HouseholdInitializeSystem` requires it and removes it once citizens are assigned, which is
how this mod's own leaked-household query identifies never-initialised households
(`TouristDemandSystem:268-276`). Adding it back to an initialised household would tell the game that
household had never been set up.

## A type handle belongs to one system's update, so a public chunk walk is a crash waiting

`CruiseVoyageSystem.CountAshoreFor` was a thin wrapper over a chunk walk, and
`CruiseDepartureUISystem` called it from the UIUpdate phase to fill the panel's ashore row. Clicking
a docked cruise ship crashed the game:

```
System update error during UIUpdate->CruiseDepartureUISystem: System.NullReferenceException
  at Unity.Entities.LookupCache.Update (Archetype* archetype, TypeIndex typeIndex)
  at Unity.Entities.ArchetypeChunk.GetNativeArray[T] (ComponentTypeHandle`1[T]& typeHandle)
  at TourismOverhaul.Systems.CruiseVoyageSystem.CountPassengersAshore
```

**This was not the cause of that crash** — see the entry above; the real fault was a throwing
command-buffer playback, and the same NRE recurred inside `CruiseVoyageSystem`'s own update after
this was fixed. It is recorded anyway because the pattern is genuinely illegal and the fix is worth
keeping: `GetComponentTypeHandle<T>()` and `GetBufferTypeHandle<T>()` resolve against the calling
system's `SystemState` and are only valid while *that* system is updating.

The fix is the one the skill states for the frontend and which applies just as well between two
managed systems: **publish the answer from the system that knows it.** The count is now taken once
per update where the handles are legal, into a `Dictionary<Entity, AshoreCount>`, and every reader
gets a lookup that touches no ECS state. That is also cheaper than it was — the walk previously ran
once per docked ship per update *and* once per interface frame.

The general rule: a method that walks chunks must be private to its system. If another system needs
the number, it needs the number, not the walk.

## The ship's hold has exactly one lever, and it is gated on a component on the stop

Two facts settle how a vessel can be parked at a quay, both traced.

**`PublicTransport.m_DepartureFrame` has one writer in the whole game** —
`TransportBoardingHelpers.BeginBoarding:378/:388`. So once pushed forward, nothing moves it back
until the vessel begins boarding somewhere again. It is a safe field to hold.

**`StopBoarding` only consults it on one of four paths.** `TransportWatercraftAISystem:797-800`
sets `flag` from `BoardingVehicle.m_Vehicle` on the stop behind the target waypoint, and the hold at
`:807` is `if (flag && frame < m_DepartureFrame) return false`. So:

- `flag` false — `:850` clears `Boarding` and returns true. **The departure frame is never read.**
- `forcedStop: true` from `:255-259` (target gone or pathfind failed) or `:316-318` (no longer at
  path end) — the whole block at `:801-822` is skipped.

That last one matters for "sometimes": `Game.Routes.BoardingVehicleSystem` nulls
`BoardingVehicle.m_Vehicle` on **every stop in the city** whenever any waypoint anywhere is `Updated`
or `Deleted`, or after a load, if the named vehicle's `Target` does not resolve back to that stop. A
ship parked for twelve in-game hours is exposed to that for the whole call, and whether it fires
depends on unrelated player activity.

Which of the four actually fires has not been measured yet. `ReportEscape` logs the readings that
separate them.

## `LodgingProvider` is the mod's definition of "hotel", so adding one has consequences

`CruiseVoyageSystem` gives a cruise terminal a stand-in `LodgingProvider` with `m_Price = 0`, which
is what keeps its passengers out of `TouristLeaveSystem:68`. That immediately crashed
`HotelWelcomeSystem.UpdateBonus` with a `NullReferenceException`, and the reason is worth keeping.

`HotelWelcomeSystem` treats **bare `LodgingProvider` as the definition of a hotel** — deliberately,
per the comment at `:63-71`, widened from `LodgingProvider + PropertyRenter + Renter` so that
signature hotels are not missed. So the harbour read as a hotel that had just opened: it was given a
welcome boost, stocked with lodging it cannot sell, and then indexed for its `Renter` buffer, which
a harbour does not have. `chunk.GetBufferAccessor` returns a *default* accessor for a chunk without
the buffer rather than failing, and the default throws on indexing.

Two lessons, both already in the skill's list and both worth a concrete instance:

**A shared marker is state, not a cause.** Before adding a native component to an entity that would
not normally carry it, search every consumer. Here, three of the mod's own queries key off bare
`LodgingProvider` (`HotelWelcomeSystem` twice, `TourismDiagnosticsSystem` once) and three others
happen to be safe only because they additionally require `PropertyRenter` or `Renter`. That is luck,
not design — anything added later that keys off the bare component will need the same exclusion.
`CruiseTerminalLodging` exists to be excluded, and is.

**`chunk.GetBufferAccessor` on a chunk without the buffer is a latent crash, not an error.** Guard
with `chunk.Has(ref handle)` — `CleanUpLeakedHouseholds` already did. This was a real pre-existing
bug that the cruise terminal merely made reliable: the same query was widened specifically to admit
placed hotels that lack the renting components, so a signature hotel without `Renter` would have
tripped it too.

## The surge multiplier is clamped, and scaling capacity moves it the wrong way

`EconomyUtils.GetServicePriceMultiplier:548-551`:

```csharp
return math.lerp(0.7f, 1.3f, math.saturate(1f - serviceAvailable / (float)maxServiceAvailable));
```

Two things follow, and `LeisurePricingSystem` originally got both backwards.

**It is clamped to [0.7, 1.3].** Whatever else is true, this term can move a price by at most ±30%.
It can never explain a large overspend, so it is never the right place to look for one.

**Raising `m_MaxService` raises the price.** For a given stock, a larger maximum shrinks
`available/max`, which moves the lerp toward 1.3. Raising it also lifts the production ceiling so
stock can grow to meet it, which pulls back the other way — the net is genuinely ambiguous. What is
not ambiguous is that "more capacity means cheaper visits" is not a safe reading of this function.

The lever that does scale the charge is `m_ServiceConsuming`, at `LeisureSystem:102` and `:125`:

```csharp
num2 = math.max((int)((float)serviceCompanyData.m_ServiceConsuming / kUpdateInterval), 1);
int num4 = (int)((float)num2 * marketPrice * num3);
```

Same shape as lodging: the price is derived output, consumption is the input. Note `num2` also
comes out of the venue's stock, so cutting it leaves availability higher and nudges the surge term
toward 0.7 as a second-order effect — and note the `max(..., 1)` floor, which is why scaling below
`kUpdateInterval` (5) does nothing at all.

Measured, before the fix: non-lodging spending ran at ~24,000 per household per in-game day against
a budget allowing 1,050, i.e. ~23x. Leisure was ~71% of it. Wallets emptied in well under one
in-game day and tourists were evicted as `TouristNoMoney` in waves — `NoTarget` and `NoHotel` stayed
flat at 5 and 11-13 throughout, so it was never routing or lodging.

**Revenue caveat.** Money paid and stock consumed both scale with `num2`, so revenue per unit of
stock is unchanged, but revenue per visit falls with the setting. Venues earn proportionally less
unless visit numbers rise to compensate. Watch for leisure company insolvency after a large cut.

## What the guest pays is not what the hotel receives

`LodgingProviderJob.Execute:138-158` settles the two sides with different arithmetic:

```csharp
float num5 = num4 * marketPrice;                                  // per guest, per update
EconomyUtils.AddResources(Money, -(int)num5, m_Resources[renter]);   // :145 — truncated
int amount = Mathf.RoundToInt(num5 * (float)num6);                   // :148
EconomyUtils.AddResources(Money, amount, m_Resources[entity]);       // :150 — rounded once
```

A wallet loses `(int)num5`; the company receives the untruncated total rounded once over the whole
hotel. At the shipped rate (30/32 x 50 = 46.875 → 46) that is about 2% apart. The spending ledger
measures money leaving tourists, so it must take `guests x (int)num5` — the company's receipt is a
different quantity that happens to look like the same one.

`HotelCapacitySystem` was reporting the company figure. Now both its paths report the wallet one.

## Observing a native system instead of replacing it

`HotelRoomMultiplier` defaults to 1, and the multiplier being above 1 is `HotelCapacitySystem`'s
enable condition — so on a default setup it stood down, `LodgingProviderSystem` did the billing,
and `LodgingChargedSinceReset` stayed zero. Hotel spending read 0$ for every player who had not
raised the multiplier, and every other category's share was overstated to match.

The fix is an observation walk on the inactive branch: reproduce the native guest count, multiply
by the traced per-guest charge, write nothing. Two things make it safe to run beside a system that
is live:

- **The count does not depend on ordering.** Non-tourist renters are dropped and the overflow above
  capacity is evicted (`:117-137`) before anyone is billed, and both are deterministic from state
  that can be read. Applying the same filters gives the same number whether the native job has
  already run this frame or is about to.
- **Reads go through `EntityManager`, not chunk handles.** `EntityManager.GetBuffer` settles the
  native job's writes to `Renter` before the read; `ToArchetypeChunkArray` does not, and would race
  it.

The tick that hands the native system back is skipped. On that tick there is no charge to attribute
either way — the native system was disabled when it would have run, or we billed the same guests
ourselves — so counting it would report money nobody paid.

## The /mo. row is a sliding window, and windows have to be saved

Two earlier attempts at this row failed the same way: a calendar accumulator, then a smoothed rate,
both held in system fields. CS2 saves entities, not systems, so both reset on reload — and since a
displayed month is one in-game day, over an hour of real play, they spent most of their lives
meaningless.

It is now a ring of 128 per-slice counts of 2048 frames each, tiling the 262144-frame window
exactly, on a serialized singleton with a `DynamicBuffer`. Two details that are easy to get wrong:

- **Bucket indices must be absolute** (`frameIndex / kFramesPerBucket`), not ring positions. The
  distance between two absolute indices is what says how many slices to clear; ring positions
  cannot tell "one slice on" from "one slice short of a full lap".
- **The "never written" sentinel is -1 and must not be treated as a distance of zero.** Doing so
  walks from bucket 0 to the current one — millions of iterations on a mature save — to clear 128
  slices. Both -1 and any gap of a lap or more mean the same thing: clear everything.

The window total is cached in a field and re-derived in `OnGameLoadingComplete`. Two UI systems read
it at interface frequency, and summing 128 entries for each of them would be work done hundreds of
times a second for a number that changes every few seconds.

## The frontend cannot be read, only measured

`F:\CS2Decompiled` holds the C# assemblies only. The interface is TypeScript compiled into packed
`.cok` archives, and the locale strings are packed with it. Neither is greppable. Building the
demand bar took roughly a dozen build-and-look rounds because of this, and most of them were spent
guessing where one log line would have answered it. If a frontend question comes up, log first.

Things that cost a round each, all of which now have one-line answers:

**Class map values are multi-class strings.** `classes.title` is `"title_TAF title_PYv title_bwV"`,
not one name. `"." + value` therefore builds a *descendant* selector matching nothing, silently.
One value even contains a literal `undefined`. Split on whitespace and join with dots — see `sel()`
in `ui/src/mods/tourist-demand.tsx`. Passing the raw string as `className` is fine; only selectors
break.

**The game usually wants data, not markup.** Both surfaces looked like they needed a component
built to match, and neither did. Registering tourism in `DemandType` / `demandColors` /
`demandIcons` made `DemandSection` render the whole thing. `DemandBars` turned out to take its bars
as `items: [{key, color, value}]` — one appended entry. The class map there is geometry
(`maxBarHeight`, `barGap`, `rangeFill`), which correctly indicates the bars are computed into a
fixed SVG; the wrong conclusion was that a matching bar had to be drawn.

**Missing text means an empty element, not a missing one.** For a registered type the game builds
the full structure and leaves the strings blank, because the locale key does not resolve. The
section title is `[class*="title_"]` inside the section; the pane's are `[class*="title_"]` and
`[class*="paragraphs_"]` under `infoColumn`. Fill those. Appending a node instead always looks
wrong however it is anchored, because the real elements are already sitting above it.

**The title locale namespace does not exist.** Sixteen candidate patterns were probed and ten
registered simultaneously with marker letters; none rendered. The game does not build the section
title from a key on the type name, so there is nothing for a locale entry to hook. Writing into the
element is the fix, not a workaround.

**`useCachedLocalization` is per-consumer.** Patching the object it returns does not intercept the
calls native components make. That diagnostic does not work; do not try it again.

**Wrap the content, not the page.** `CityInfoDemand` is the scroll container: a sibling appended
after it renders outside the panel, full-bleed across the toolbar. `DemandSection` is the thing
inside the list. Its props are `{type, demand, factors, onHover, onSelect, className}` — `onHover`
and `onSelect` are **required**; omitting them makes every hover throw inside the native handler,
which an error boundary then catches and re-renders from, producing what looks like a performance
collapse.

**`__Type` must match.** Managed bindings the native UI consumes carry it. Factor rows expect
`Game.UI.InGame.FactorInfo`; ours said `TourismOverhaul.DemandFactor` and rendered nothing.

## The zero-radius origin — the root of almost everything

`TouristFindTargetSystem:99-104` builds its pathfind origin without setting `m_Value2`, the origin
search radius. `CommonPathfindSetup.SetupCurrentLocationJob:83`:

```csharp
if ((FindTargets(entity, entity, 0f, ...) != 0 && flag)
    || ((m_Methods & PathMethod.Flying) == 0 && num <= 0f))
{
    return;
}
```

With `num = 0` and no `Flying` method the job returns before the road fallback (`:101`), the airway
lookups (`:105-128`) and the radius search (`:130`). The only thing that can supply an origin is the
zero-radius `FindTargets` in the condition itself, which succeeds only where a pedestrian lane lies
directly under the household.

Road connections sit on such a lane. Air and sea connections at the map edge do not. Measured: 34%
eviction by road against 94-98% for everything else, unchanged by free rooms, arrival rate, or which
building the arrival was placed in.

Replaced by `TouristTargetSearchSystem` with a 150m radius and three attempts. `NoTarget` went from
20,122 per month to 7.

**Do not "simplify" this back to the native system.** It looks like a pointless copy until you know
what the one changed field does.

## Things that are counted per party, not per person

- **Hotel rooms.** `HotelReserveJob:182-189` decrements `m_FreeRooms` once per household. A family of
  four takes one room. So tourists ÷ occupied rooms ≈ 2.3, which looks wrong and is not.
- `HotelRoomsPerTourist` is measured against headcount while rooms are consumed per party, so the
  "city wants N rooms" figure is roughly 25x overstated. Harmless — only its sign is read — but the
  number is meaningless as displayed.

## Time

- 262,144 frames per in-game day. `GetUpdateInterval` must be a power of two.
- `TimeSettingsPrefab.m_DaysPerYear = 12`, so **one in-game day is one displayed calendar month**.
- `GetCurrentDateTime().Month` is useless: `day = 1 + floor(daysPerYear * normalizedDate) % daysPerYear`
  never exceeds 12, and `CreateDateTime` does `AddDays(day - 1)` from January, so the month is always
  1. Derive months from `normalizedDate * 12` instead.

## Lodging is a commodity, not a price

`LodgingProviderSystem:138-158`. A hotel holds a stock of `Resource.Lodging` and each guest consumes
`m_TouristLodgingConsumePerDay` (ships at 30) per day, paying `consumed x market price`. The nightly
rate is emergent, not authored: 30 x 50 = 1,500.

`LodgingProvider.m_Price` is derived output, not input. To change the room rate, scale consumption —
scaling the market price fights the resource economy.

## Zone membership lives in two fields

- `BuildingSpawnGroupData` (shared) — what may be **built** where. `ZoneSpawnSystem:288`.
- `SpawnableBuildingData.m_ZonePrefab` — where a building may **stand**. `ZoneCheckSystem:337`.

Move only the first and buildings spawn then condemn on the same tick. `BuildingInitializeSystem`
derives the first from the second (`:1024`) and also uses it to widen the zone's height range
(`:1045-1061`).

`CondemnedBuildingSystem` deletes a quarter of condemned buildings every 64 frames, and
`ZoneCheckSystem` only re-examines buildings inside recently changed zoning bounds (`:475-484`) — so
a condemnation during load is never revisited and is fatal within seconds.

## Serialized state that must be restored

`AttractivenessProvider.m_Attractiveness` is serialized. `AttractionCrowdingSystem` scales it, so it
keeps the authored value in a `NativeHashMap` and always writes `base x factor`, never a
read-modify-write. It restores every base value on disable and on destroy. **Any future system that
damps a serialized value must do the same** or it ratchets the save downward permanently.

## A citizen is a record, not a body

`Citizen` entities hold state. The thing that physically moves — walks, boards, drives — is a
separate creature entity, and `CurrentVehicle` lives on that one. `Game.Citizens.CurrentTransport`
is the link between them, the same hop `CommonPathfindSetup:88-95` makes.

Looking for `CurrentVehicle` on the citizen silently finds nothing, which read as "tourists never
use transport" for several rounds. `ResourceBuyer`, by contrast, *is* on the citizen
(`CitizenBehaviorSystem.GoShopping` adds it there). Check which entity a component belongs to
before concluding a behaviour does not happen.

## Money paths worth knowing

- **Lodging** — `LodgingProviderSystem:138-158`. Guest pays, hotel company receives. Continuous,
  every tick, for as long as a room is held.
- **Leisure** — `LeisureSystem:123-129`. Household pays, venue company receives. Price is
  `consumption x market price x GetServicePriceMultiplier(available, max)`, so it surges as a venue
  is drained.
- **Fares** — `ResidentAISystem:3922-3928`. Household pays, **the city budget** receives directly,
  not a company. Residents' and visitors' fares are indistinguishable once paid, so a split has to
  be reconstructed at the point of boarding.
- **Shopping** — settled by `ResourceBuyerSystem`. The citizen carries `ResourceBuyer` only while a
  purchase is outstanding.

## Inferring behaviour from momentary components

`ResourceBuyer` exists only while a purchase is outstanding. Sampling households every few thousand
frames misses most of them, so shopping read as 1% of tourist spending while a quarter of it sat in
"unattributed". The fix was to stop inferring: `TouristShoppingSystem` grants the need, so it marks
the household with `ExpectsPurchase` at that moment and the ledger clears the mark with the drop
that pays for it.

The general rule: if this mod causes the behaviour, record it directly. Only infer what the game
does on its own, and expect to lose most of it if the marker is short-lived.

The same reasoning gave exact figures for lodging (counted in `HotelCapacitySystem` where guests are
billed) and fares (reconstructed from the route on the transition onto a vehicle).

## Serialized components need a version field from day one

`TourismLedger` shipped without one. Adding a fifth field made the reader run past the end of older
saves and throw `ComponentSerializerException: Data size mismatch`. Renaming the type to
`TourismLedgerData` is what made those saves loadable again — the old name no longer resolves, so
stale data is skipped rather than misread.

Write a version int first, always. Add new fields at the end and read them conditionally.

## Publishing

- Verbs are `Publish` (first upload), `NewVersion` (new package), `Update` (metadata only). There is
  no `New`.
- `ModId` is **not** written back by the publisher. Set it by hand. It is 153543.
- `ShortDescription` must be 200 characters or fewer; the upload is rejected, not truncated.
- The `ChangeLog` field is published verbatim per version — put only that version's notes in it.
- The UI and managed halves deploy independently. Webpack can fail while the C# build succeeds,
  shipping a stale `.mjs`. Check both.

## Open

- ~4,000 households per snapshot are emptied of citizens without going through the departure path.
  `HotelRoomReclaimSystem` clears them faster than they appear, so it is not harmful, but the
  mechanism is unknown.
- Arrival counting now happens on conversion (`Components/ArrivalMode`), not dispatch. Average
  wallet held should converge below the starting budget; if it does not, something tops wallets up.

## A park's crowd is a stopped clock, not a missing feature

Parks collect a dense knot of cims just inside the gate and stay empty everywhere else. The obvious
reading — the game has no way to spread visitors around a lot — is wrong, and chasing it leads to
rewriting position selection, which is not the problem.

The spreading exists. `PathfindTargetSeeker:391-410` walks the building's `SpawnLocationElement`
buffer — every bench, viewpoint, activity location and `HangaroundLocation` lawn — counts the
candidates, draws one at random, and penalises the rest by `m_SetupQueueTarget.m_RandomCost`
(30 for residents, `ResidentAISystem:3077-3085`):

```csharp
num2 = random.NextInt(num3);
for (int j = 0; j < dynamicBuffer.Length; j++)
{
    float cost2 = math.select(cost, cost + m_SetupQueueTarget.m_RandomCost, num2 != 0);
    num2 -= AddSpawnLocation(...);
}
```

For an area candidate it draws again, one sub-lane out of the area's triangles, in the branch at
`:653-657` where `int2 int5 = random.NextInt(bufferData.Length)` collapses the whole loop to a
single index. Two independent rolls per pathfind. Frequent re-pathing would fill a park.

What is missing is the re-pathing. It happens in exactly one place, `ReachTarget:2234-2280`, and
both of that block's exits are shut:

- The trigger is `random.NextInt(2500) == 0`, evaluated per creature tick. `ResidentAISystem`
  processes `frameIndex % 16` (`:4578`), so a creature ticks once every 16 frames and the expected
  wait is 40,000 frames — about a sixth of an in-game day, over ten minutes of real time in one
  spot.
- The move is then gated on `GetIgnoreFlags` returning a flag the visitor does not already hold,
  and those flags alternate: `IgnoreBenches` after a bench, `IgnoreAreas` after a lawn. When the
  building offers only one of the two kinds, the scan at `:2345-2372` finds nothing new, falls
  through to `resident.m_Flags |= ResidentFlags.CannotIgnore` (`:2374-2377`), and `GetIgnoreFlags`
  returns `None` for the rest of the visit (`:2325-2328`). The visitor is frozen permanently.

So the pile is arrivals stopping at whatever the pathfinder priced cheapest — near the gate,
because 30 cost units is small next to a walk across a large lot — and never being asked again. It
is invisible at vanilla visitor numbers and obvious at this mod's.

Three things follow for anyone touching this:

1. The lever is `PathFlags.Obsolete` on the creature's `PathOwner`, nothing else.
   `CreatureUtils.RequireNewPath` reads it on the next tick and `FindNewPath` re-rolls both draws.
   Writing transforms or `HumanCurrentLane.m_LanePosition` by hand fights `HumanNavigationSystem`,
   which recomputes both every tick from `MoveAreaTarget`.
2. Do **not** clear `ResidentFlags.Hangaround` when forcing the re-path, even though the native
   block does. `ReachTarget:2306-2313` deletes a creature that reaches its target without it — the
   visitor is treated as having gone inside. Leaving it set means a re-path that resolves to a
   non-hangaround target leaves the visitor standing there instead of vanishing, and the game sets
   the flag again on arrival regardless.
3. `ResidentAISystem`'s creature query excludes `GroupMember` (`:4536`) because a follower does not
   path for itself. Any system nudging visitors has to exclude them too, or it is nudging entities
   that cannot act on it. Moving the leader moves the family.

Tested in a live city since: re-pathing alone did **not** clear the pile. The section below is why,
and it is the part that matters — read both, this one is only half the story.

## The lawn pile is one point, not a crowd of choices — WRONG, see the section after this

**This section's conclusion is false.** Points 1 and 3 below are accurate readings of the code, but
the conclusion drawn from them — that every visitor is aimed at one triangle vertex — is not,
because point 2 is only half the story. `ResidentAISystem:2054-2059` calls
`CreatureUtils.SetRandomAreaTarget:1163-1218` on the final path element whenever it is an area lane,
and that picks a triangle weighted by its area, a uniform random barycentric point inside it, and
`endCurvePos = random.NextFloat(...)`. The hardcoded `0.5` is a placeholder overwritten before the
creature walks anywhere. **The game already spreads arrivals across a lawn.**

Kept rather than deleted because the parameterisation in point 3 is correct and load-bearing — it is
how `Reseat` places a visitor — and because the failure mode is instructive: a `0.5` marker built on
this reading could never match, so the system silently did nothing for two rounds.

Three facts, in the order they matter:

1. **A rectangular lawn has exactly one connection lane.** The pathfinder targets an area's lanes,
   not the area. `AreaConnectionSystem:309-347` emits one lane per edge shared by two triangles, and
   `GeometrySystem.Triangulate:865` is plain ear clipping with no subdivision —
   `triangles.Length = nodes.Length - 2`. Four nodes → two triangles → one shared edge → one lane.
   The random sub-lane draw at `PathfindTargetSeeker:653-657` is drawing from a set of size one.

2. **That lane is targeted at a hardcoded curve position.** `PathfindTargetSeeker:665`:

   ```csharp
   AddTarget(ref random, target, subLane, 0.5f, cost, flags);
   ```

   and `HumanNavigationSystem:1208` copies it onto the creature verbatim:
   `currentLane.m_CurvePosition = pathElement2.m_TargetDelta`.

3. **0.5 is the apex.** `CreatureUtils.CalculateTriangleTarget:527-546` turns the pair
   (`m_LanePosition`, `m_CurvePosition.y`) into a point: `lanePosition` slides along the triangle's
   base edge, `curveDelta` runs from that edge toward the apex.

   ```csharp
   float num3 = curveDelta * 2f;
   num3 = math.select(1f - num3, num3 - 1f, curveDelta > 0.5f);
   t = math.sqrt(math.saturate(1f - num3)) * math.saturate(1f - num / len);
   ```

   At `curveDelta == 0.5`, `num3 == 0`, so `t ≈ 1` — the apex itself. Every visitor the park ever
   receives is aimed at one triangle vertex. What keeps them apart is collision avoidance shoving
   them sideways, which is exactly what a dense pile of cims looks like.

And it is computed once. The navigation loop skips the entire recompute once the creature has
arrived (`HumanNavigationSystem:850`):

```csharp
if ((currentLane.m_Flags & (CreatureLaneFlags.EndReached | CreatureLaneFlags.WaitSignal)) == 0
    && currentLane.m_Lane != Entity.Null)
```

So the two knobs that place a settled visitor are reachable, and one of them is durable:

- `m_CurvePosition.y` is **not** written for a settled area visitor. `MoveAreaTarget` only writes
  `curveDelta.x` (`:1409`, `:1425`, `:1446`, `:1454`), and `.y` is set from the path element only
  while advancing through the path, which has ended. Writing it sticks.
- `m_LanePosition` is **not** durable — collision avoidance lerps it 0.5 of the way to its own value
  every tick (`:1330`), and drift rewrites it while moving (`:831`). Write it as a hint, do not rely
  on it.
- Clearing `EndReached` is what makes the recompute run. The creature then *walks* to the new point
  under its own power; `:974` sets `EndReached` again when it stops. No teleport, no pathfind.

Inverting the shaping matters. Sampling `curveDelta` uniformly bunches people near the two apexes,
because `t = sqrt(1 - |1 - 2c|)` is steep at the ends. For an even spread pick `t` first and invert:
`c = t²/2` or `1 - t²/2` for the two-triangle lane, `c = 1 - t²` for the single-triangle branch
(`areaLane.m_Nodes.y == m_Nodes.z`, handled at `MoveAreaTarget:1400`).

`m_CurvePosition.y == 0.5f` doubles as a free "never spread" marker: it is the pathfinder's value and
nothing else produces it, so no per-creature component is needed to remember who has been moved.

**Benches were never the problem.** `CalculateTransformPosition:337-360` walks the prefab's
`ActivityLocationElement` buffer and asks the moving-object search tree whether each slot is taken:

```csharp
iterator.m_Found = false;
movingObjectSearchTree.Iterate(ref iterator);
if (iterator.m_Found) continue;
```

and returns false when none are free, so the object is refused. Seats are capacity-limited by the
game. Areas have no capacity concept at all, which is why capacity had to be invented for them —
from the lane's `Curve.m_Length`, whose square approximates the patch's floor area.

## On a resident creature, almost nothing is guaranteed

This is what actually cost four rounds on the park crowds. Three separate attempts to define "a
visitor standing in a park" each excluded most of the population, and each failure looked identical
from outside: a system that ran, logged nothing, and changed nothing.

**`ResidentFlags.Arrived` and `Hangaround` are set in exactly one place**, `ReachTarget` (`:2294`,
`:2281`). `ReachTarget` is reached only from `TickWalking`. Group members go to
`TickGroupMemberWalking` (`:1257-1300`), which never calls it — so **anyone travelling with their
household can never have either flag**, however long they stand still. `ResidentAISystem` splits
them at `:4536`/`:4537`; copying that `Exclude<GroupMember>` into a mod query hides most of a crowd.

**`Divert` is removed on arrival.** `ReachDivert:2476` does
`m_CommandBuffer.RemoveComponent<Divert>(jobIndex, entity)` and *then* calls `ReachTarget`. A
tourist reaching an attraction therefore ends up settled with no `Divert` component at all.
Requiring it in a query excludes precisely the population that arrived successfully.

**`PathOwner`, `Target`, `HumanCurrentLane` and `Divert` are all optional.** The game reads them
with `CollectionUtils.TryGet` (`ResidentAISystem:862-864`) and reaches `PathOwner` through a
`ComponentLookup` rather than a chunk handle. That is the specification, not a style quirk.

So: require `Game.Creatures.Resident` and `HumanCurrentLane`, read everything else per chunk with
`chunk.Has`, and treat absence as the quiet case — no `Divert` means no errand, no `PathOwner` means
no search in flight, no `Target` means nothing stale to validate. Ask the **lane** whether a creature
is parked (`CreatureLaneFlags.Hangaround | EndReached`), because navigation state is the one thing
both populations carry and it is set by the shared `HumanNavigationSystem`.

The general lesson is duller and more useful than any of the specifics: **when a system that should
act does nothing, instrument the filter before re-reading the mechanism.** A counter that splits the
walked population by rejection reason is a dozen lines, and it located this in one log line after
three rounds of confident, wrong code reading. Log it unconditionally and rate-limit it — a log
gated on "did something" cannot distinguish "not running" from "running, nobody qualifies", which
are the two cases you actually need to tell apart.

## A value the game recomputes cannot be set once — it has to be re-applied after every rewrite

`AttractionCrowdingSystem` shipped for several versions and never did anything measurable. Two
independent reasons, either of which alone would have hidden the other.

**It counted the wrong thing.** It tallied tourist households by `Target`. A tourist household's
`Target` is its hotel, so for a park the crowd count was essentially always zero.

**Its writes did not survive.** `AttractionSystem:85-122` rebuilds `m_Attractiveness` from prefab
`AttractionData`, upgrades, efficiency, park maintenance and terrain. It has interval 16 and
processes one of 16 `UpdateFrame` groups per run, so every building is rewritten every 256 frames.
A factor written every 1,024 frames was live for 256 at most — an eighth of the time — and the
"capture the authored base once" bookkeeping was protecting against a ratchet that could never
happen, because the game hands back a fresh base every cycle.

The shape that works for any game-recomputed value:

- Order the modifier **after** the recomputing system (`UpdateAfter<Mine, AttractionSystem>`).
- Run it every frame, but filter the query with `SetChangedVersionFilter` on the component, so it
  only touches chunks the game has just rewritten. A system's own writes carry its own version,
  which is not newer than its `LastSystemVersion` on the next run, so they do not re-trigger it.
- Keep the value last written per entity and skip any entity whose current value still equals it.
  That makes a chunk flagged changed without a real rewrite harmless — nothing is damped twice.
- Nothing to restore on disable or save: stop applying, and the game restores the base within one
  cycle.

And the reason it mattered at all: tourists roll `LeisureType.Attractions` 30% of the time before
any other roll (`SelectLeisureType:524-527`). That route ends in `SetupAttractionJob`, over every
building with an `AttractivenessProvider` (`CitizenPathfindSetup:853`), and never consults
`LeisureProvider` — so the park gate, which works by removing that tag, could not see it. With
tourists at ~99,000 the busiest park climbed to 721 while closed.

**The game has no post-save hook.** `Game.Serialization` offers `PreSerialize`, `PreDeserialize`
and `PostDeserialize` only. Anything reverted for a save stays reverted until the owning system
next runs, so a system that reverts in `PreSerialize` should wake often enough to reapply promptly
— here, every 16 frames with the full work still every 512.

## A citizen with a `TravelPurpose` cannot start a queued trip

`TripNeededSystem`'s citizen query excludes `TravelPurpose` outright (`:1966`), along with
`ResourceBuyer`, and requires `CurrentBuilding`. So a `TripNeeded` handed to a citizen who is busy
somewhere — sitting in a museum, eating, at a leisure venue — is not refused, it is simply never
looked at. It waits until whatever they are doing ends and the purpose comes off.

Anything that sends citizens somewhere has to take the purpose away as well as add the trip, and has
to keep doing it: a single pass catches only the citizens who happened to be idle at that moment.
Measured in the cruise recall: about 280 parties per call held a journey home that could never run,
and the giveaway in the log was a queue that never moved with none of them waiting on the pathfinder.

The mirror of that is not to touch citizens whose trip *can* run. Clearing the path of one already
walking, or already waiting on a route search, restarts a journey that was going to finish — with a
refresh every 2048 frames, only parties whose whole walk fitted inside one window ever arrived.
"Already on the way" has to be tested precisely: a body in the world whose `Target` is the
destination, or no body, no `TravelPurpose`, and the trip queued.

## A vehicle hold is only as good as the stop's claim on the vehicle

`PublicTransport.m_DepartureFrame` is the only lever that keeps a vessel in port, and `StopBoarding`
(`TransportWatercraftAISystem:797-807`) consults it only when the stop behind the vehicle's `Target`
carries a `BoardingVehicle` naming that vehicle. With the field blank, `:850` clears `Boarding` and
the vessel sails, hold or no hold.

`Game.Routes.BoardingVehicleSystem` blanks that field on **every** stop in the city after a load, and
whenever any waypoint anywhere is `Updated` or `Deleted`, keeping it only where the vehicle's
`Target` still resolves back to the stop (`IsValidBoarding`). A vessel parked for hours is exposed to
that for the whole call, which is why the fault was intermittent and why it appeared right after a
load. Measured: a ship left 62,613 frames into a call with 1,100 passengers ashore.

A hold that has to survive a long dwell therefore has to re-assert the claim, not just the frame.

## Pricing a stop cannot separate two kinds of passenger

`PathUtils.GetTransportStopSpecification:1562` prices boarding as
`max(m_VehicleInterval * 0.5, m_AverageWaitingTime) - stopDuration`. `m_VehicleInterval` is the live
figure `TransportLineSystem:194` recomputes, and on a line deliberately held to one vessel it is
large — so boarding a cruise ship costs hundreds where a bus costs a few.

That asymmetry is what keeps commuters off the ship, and it is the same asymmetry that sends the
shore party to an ordinary ferry when one serves the same sea connection: cost belongs to the stop,
not to the traveller. The two groups cannot be told apart by price, in either direction. What the
stop *can* distinguish is *when*, which is why the pier's window is time-based — and a shore party
that leaves the city by another line has to be released rather than waited for.

Writing a waiting figure is also not the same as pricing the stop. `WaitingPassengersSystem:177-192`
rebuilds the average from the stop's history every 256 frames and tags the waypoint `PathfindUpdated`
only when that rebuild changes the value; the pathfinder reads the cost only after such a tag. A
figure written on its own never reaches the graph at all.

## A citizen can be nowhere, and then no trip can reach it

`TripNeededSystem`'s citizen query requires `CurrentBuilding`. A citizen whose body is deleted other
than by arriving loses its `CurrentTransport` (`ReferencesSystem`) and is given no building, so a trip
queued for it is never looked at. `ResidentAISystem.ReturnHome` does exactly that to a body with no
path home (`NoPathToHome`). A tourist's home is its hotel, which for a cruise party is the terminal,
so a party that wanders somewhere without a path back produces these.

Measured at a cruise deadline: 435 parties, about 1,300 people, with a trip queued and neither a
building nor a body. The count grew through last call, and re-issuing the trip did nothing. What they
carried: `Arrived`, `Citizen`, `HouseholdMember`, `TripNeeded`, `UpdateFrame` and the usual owners and
flags, with no `CurrentBuilding`, `CurrentTransport` or `TravelPurpose`.

Giving such a citizen a `CurrentBuilding` is not moving a body, because there is none to move. The
game spawns a body at that building when it serves the trip. The recall uses the last building the
sweep saw the citizen in, so the player sees it walk back, and the terminal on a second failure,
because a second failure means there is no path from that building either.

## Moving a main-thread read into a job moves the wait, not just the work

The first main-thread read of a component type that a job in flight writes completes every job
writing it. On a busy frame the creature and vehicle chain writes `Target`, `CurrentTransport`,
`CurrentVehicle`, `Resident` and `PublicTransport`, so any one of those reads cost 5-8 ms regardless
of how little was read. Narrowing `CompleteDependency()` to `CompleteDependencyBeforeRO<T>()` for the
exact types helped where a system touched few types. For the cruise system it only moved the wait:
taking the shore sweep off the main thread made the vessel code's first `PublicTransport` read the
new wait, and "serve ships" went from 0.02 to 4-6 ms per update.

The fix was to put every reader of that chain's output in jobs scheduled after it (`ShorePartyJob`,
`VesselJob`), and to have the main thread decide from the previous job's observations and this mod's
own components, which nothing else writes. A decision made one update (16 frames) late was
acceptable everywhere except where the game gives a fixed window: the boarding hold has to land
inside the 60 frames `TransportBoardingHelpers:368` allows, so holds go to the job as requests and it
applies them in the same frame.

## `ResetTrip` is how you turn a walking body round

A queued `TripNeeded` for a citizen whose body is already out on an errand is served only once the
errand ends. To re-target a body in the world, create an entity with `Event` and
`Game.Creatures.ResetTrip` naming the creature and the new target, as `TripNeededSystem.ResetTrip`
does. `TripResetSystem` drops any detour, clears the arrived and hang-around flags, marks the path
obsolete, and sets the new target and travel purpose, and `ResidentAISystem.FindNewPath` re-paths it
with pedestrian, taxi and public transport. Leave a body that is riding a vehicle alone: every game
system that emits `ResetTrip` does, and the vehicle's own AI owns it until it steps off.

## Every rule around the hotel trigger has to count rooms and people the same way

The game builds a hotel while `tourists x m_HotelRoomPercentRequirement > rooms`
(`CommercialDemandSystem:187`): citizens on the left, rooms on the right, and a room takes a whole
party (`HotelReserveJob` decrements `m_FreeRooms` once per household). Three of the mod's own figures
feed that inequality, and each one has been wrong in a different direction:

- **The requirement.** Applied per citizen until 1.9.1, it asked for about two rooms per party, so
  hotels were built at roughly 36% occupancy and never stopped. Now rooms per party / party size.
- **The bed ceiling on the tourist target.** A head count capped at the room count held occupancy at
  1.4 / 2.3 = 61%, below the 83% the per-party requirement needs, so after 1.9.1 no hotel was ever
  built again once a city had one. Reported by players within a day of the release. Fixed in 1.10.1
  by capping at rooms x party size.
- **The "Hotel rooms attract tourists" term** (`roomDriven` in `ComputeTarget`): rooms x occupancy
  setting, also a head count taken from rooms, so the default 80% is really about 35% of beds. Left
  alone deliberately. Converting it to beds would put the target above the 83% trigger by itself, and
  since the term grows with rooms, every hotel built would call for the next one: the runaway again.

Before changing any of them, work the equilibrium through: where occupancy settles, and whether the
trigger fires there. A change that is correct in isolation can switch hotel building off, or on
forever.

## An outside connection's declared type says nothing about whether anyone can use it

`OutsideConnectionData.m_Type` is authored on the prefab. A map ships air, sea and rail markers
whether or not the player ever builds an airport, a harbour or a rail line to them, and
`BuildingUtils.GetRandomOutsideConnectionByParameters` — the game's arrival pick — matches on that
declared type alone. So vanilla rolls 50% of tourists for air in a city with no airport, and a map
with three rail markers and one rail line sends two-thirds of its rail arrivals to the two dead ones.

What "served" means is a passenger route reaching one of the connection's stops. Stops record the
waypoints of the routes using them in a `ConnectedRoute` buffer, and the stops sit somewhere below
the connection in its `SubObject` tree — `BuildingUtils.GetNumberOfConnectedLines` is the game's own
walk. The route is the waypoint's `Owner`; its `TransportLineData` says whether it carries
passengers and by what. Road needs none of this: a road connection sits on the road.

The trap this created was quiet. The mod's rebooking pass treated every tourist without a room as a
displaced guest, new arrivals included, and gave them rooms without checking they could reach them.
An arrival at an unserved connection got a room, sat at the map edge with it, and was only cleared by
the stranded sweep after 1.5 in-game hours — while counting as a tourist and holding a room. A
player reported it from reading the logs.

## The tourist target search fails from where arrivals stand — measure it, do not assume it

The mod's `TouristTargetSearchSystem` fixed the native zero origin radius and was believed to work.
It did not, and it never showed, because the rebooking pass booked every arrival into a room before
the search answered. Removing that for new arrivals sent `TouristNoTarget` to about nine arrivals in
ten overnight.

Measured with per-origin tallies: 0 found in several thousand searches started from a rail line's
city station, about one in five from road connections — while ten valid hotels held 2,520 free rooms
by `CitizenPathfindSetup.SetupTouristTargetJob`'s own test (free rooms, a rented building, not
inactive). The request was identical to the native one apart from the radius. Why the search fails
was not established; that it fails was, and that is what matters for a fix.

What did work all along was the visitor's own trip: booked arrivals reached their hotels by
`TripNeededSystem`'s routing along the line, transfers included. So arrivals at a served connection
are now booked into the hotel nearest where they enter the city, and the search runs only when no
room is free. Two lessons:

- A system that silently pre-empts another can hide that the other has never worked. Taking it away
  is the test.
- Tally failures by where they start before changing anything. Two rounds of plausible fixes to the
  search's origin made no difference, and the per-origin count settled it in one run: the origin was
  never the problem.

## A company's capacity is also how the game decides to build more of it

`ServiceCompanyData.m_MaxService` looks like a per-company tuning knob — a production ceiling, and
the denominator of the "not enough customers" flag and the service price. It is also the input to
commercial demand. `CountCompanyDataSystem:360-361` sums each company's clamped stock and its
`m_MaxService` per resource, and `CommercialDemandSystem:184` wants more of that resource while
`stock / capacity` is under 45%: demand is `10 × (45 − 100 × stock / capacity)`.

So raising capacity does not only make a shop roomier. It makes the whole city look short of that
kind of shop, and the game builds more until the ratio is back at 45% of the *inflated* figure. Up to
2.0.1 the leisure pricing scaled every commercial company by four, and cities kept building shops
until each held about 1.8 times its real capacity in unsold stock — invisible, because the same
inflation hid the flag and held the price near its ceiling. When 2.0.2 put ordinary shops back on
their real capacity, the over-building surfaced all at once as icons on a fifth or more of all shops,
prices at the floor, and commercial wealth falling.

Anything that scales capacity is scaling demand. The way out was to cap *stock* rather than raise
capacity: a ceiling at half keeps the price near neutral and the flag off, and because half is above
45%, demand stays at zero while the excess closes.

## "Not enough customers" clears on the company's update, not when its stock falls

`ServiceCompanySystem` evaluates the flag for a company only on that company's own update, once every
1,024 frames (256 a day, staggered across 16 update frames), and removes the icon only then. Lowering
a company's stock does nothing visible until its next update comes round. Measured: after the stock
cap took hold, the first two diagnostics snapshots still showed the icon on 218 of 1,087 shops — every
one of them under 90% stock — and the third showed 1.

That pattern — the flag on, its condition false — briefly looked like the game re-adding the icon
after the cap had acted, and a design built on that reading would have been wrong. Before inferring a
mechanism from a snapshot of a flag, check how often the flag is actually re-evaluated.

## Game 1.7 (2026-12-02): what moved under the mod

Decompiled 1.7.0f1 to `F:\CS2Decompiled_1.7.0f1`, beside the 1.6 tree in `F:\CS2Decompiled`.
`diff -rq` between them, intersected with the type names the mod mentions, gave the 65 files worth
reading. The build caught only one of the breaks. Two of the others compiled and quietly did nothing.

- **`LeisureSeekerCooldown.m_SimulationFrame` became `m_EndFrame`** and changed meaning (failure
  frame → expiry frame). It is now on every citizen (`CitizenPrefab`, `RequiredComponentSystem`) and
  never removed, so counting the component counts the population.
- **`ServiceCompanyData.m_ServiceConsuming` is dead.** Its prefab tooltip says so. A visit now uses
  production per day / (capacity × `LeisureConfigData.m_BreakEvenOccupancy`) per day
  (`LeisureUtils.TryGetServiceUsePerDay`), randomly rounded. That compiled fine and made
  `LeisureCostPercent` a no-op: the dangerous kind of break.
- **The leisure search has native capacity now**: `VisitLocationData.m_Capacity` per provider,
  occupancy from the `LocationVisitor` buffer plus inbound reservations, a lerped penalty and a hard
  cap (`LeisurePathfindParametersData`). `SetupAttractionJob` is unchanged and still has none.
- **`LeisureProvider` is read by much more than the search**: leisure-district stats, the
  park-management and park-visitor info sections, building traits, colours. Removing it as a gate is
  no longer side-effect free.
- **Signature buildings are now a subset of `PlaceableZonedBuilding`.** `SignatureBuilding` adds one
  if missing. Test `PlaceableZonedBuildingData` for "placed by hand".
- **Online shopping** (`ResourceBuyerSystem.IsOnlineShopping`) applies to any citizen buyer,
  tourists included, with odds falling as the city grows. Money still reaches the shop, but the
  tourist never walks there. Not addressed yet.
- Unchanged and safe: `TouristSpawnSystem`, `LodgingProviderSystem`, `HotelReserveJob`,
  `CommercialDemandSystem`, `ResidentAISystem.TryEnterVehicle`/`ReturnHome`/`ReachTarget`.
  `TouristFindTargetSystem` only gained `PathMethod.Pedestrian`; its zero origin radius remains.

## A sightseeing search can answer with the park the tourist is already in

Reported after Park Adventures: some parks with thousands of visitors (a 1x6 canopy park with 6,000),
others with none. Found by reading the 1.7 code, not measured in a running city. The same code is in
1.6.

- `SetupAttractionJob` (`CitizenPathfindSetup.cs:890`) has no capacity term, no hard cap, and does not
  leave out the building the searcher is in. That one costs no travel, so it is often the answer.
- `TripNeededSystem.cs:1015-1029` sees `CurrentBuilding == PathInformation.m_Destination`, gives the
  tourist the purpose in place, drops the trip and `continue`s. The line that would copy the answer
  into `CoordinatedMeeting.m_Target` is at :1359, never reached.
- `CitizenBehaviorSystem.AttendMeeting` (:588-682) returns true for every attendee of a meeting that is
  not `Done`, so none of them sleeps, shops or takes other leisure. The meeting is still `Waiting` with
  no target, so the first attendee searches again, from the same park.
- Lowering attractiveness cannot fix it: appeal is weighed against travel, and travel here is zero.
- A meeting target the mod sets itself is not known to be reachable, unlike a search's answer. A failed
  path has `m_Destination == Null`, and the meeting has to be ended then or it waits in `Traveling`.

`AttractionCapacitySystem` logs what it refused with diagnostic logging on. If parks still overfill, a
low "refused a full place" count means the visitors come by another route.
