using Game;
using Game.Citizens;
using Game.Common;
using Game.Routes;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// The cruise system's reports and log helpers, kept apart from the decisions they describe.
    ///
    /// Most of this is diagnostics and only runs with the Diagnostic logging setting on: the timing
    /// report and the Stopwatch reads behind it, the shore-leave summary, the dumps of a route and
    /// of who holds each stop. Warnings about real failures (a ship that left early, a ship that
    /// arrived empty, a party left behind) are written whatever the setting, because they are the
    /// only sign that something went wrong.
    /// </summary>
    public partial class CruiseVoyageSystem
    {
        /// <summary>
        /// Whether Diagnostic logging is on, read once per update. Everything that exists only to be
        /// logged checks this: the Stopwatch reads and the timing report, the recalled parties'
        /// classification in the sweep, the routine route and boarding dumps, and the manifest walk
        /// when a call closes, which waits for the creature jobs.
        /// </summary>
        private bool m_Diagnostics;

        // Where an update's time goes, in Stopwatch ticks, summed until the next report.
        //
        // The sweeps are the most expensive thing this mod does in a large city, and "the system costs N ms"
        // is not actionable: the cost could be the waits, the vessel service, or either sweep, and they run
        // at different cadences over different numbers of parties. Reported every kTimingReportUpdates
        // updates so a profiler capture can be read against it. Only with diagnostic logging on.
        private long m_TicksServeShips;
        private long m_TicksWait;
        private long m_TicksQueue;
        private long m_TicksHold;
        private long m_TicksLoading;
        private long m_TicksReturnParties;
        private long m_TicksSweepTerminals;
        private int m_TimedUpdates;
        private int m_TimedSweeps;
        private int m_LastPartiesAshore;
        private int m_LastVehiclesWalked;

        // Shore parties the sweeps looked at, and how many had lost the harbour as their hotel.
        // TouristHouseholdBehaviorSystem nulls a tourist's hotel whenever the household is not in
        // that building's Renter list (:74-92), and cruise parties deliberately are not, so it takes
        // the anchor away from each party every 1024 frames and the sweep puts it back within 64.
        // Restored / swept should therefore sit near 1/16; much higher means the anchor is not holding.
        private int m_PartiesSwept;
        private int m_AnchorsRestored;

        /// <summary>Updates between timing reports. 256 is about a minute of play at the system's cadence.</summary>
        private const int kTimingReportUpdates = 256;

        /// <summary>A Stopwatch reading to time from, or 0 without diagnostic logging.</summary>
        private long TimingStart() => m_Diagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        /// <summary>Adds the time since <paramref name="started"/> to a bucket, with diagnostic logging on.</summary>
        private void AddTiming(ref long bucket, long started)
        {
            if (m_Diagnostics)
            {
                bucket += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
        }

        /// <summary>Starts the timing report afresh.</summary>
        private void ResetTiming()
        {
            m_TicksServeShips = 0;
            m_TicksWait = 0;
            m_TicksQueue = 0;
            m_TicksHold = 0;
            m_TicksLoading = 0;
            m_TicksReturnParties = 0;
            m_TicksSweepTerminals = 0;
            m_TimedUpdates = 0;
            m_TimedSweeps = 0;
            m_PartiesSwept = 0;
            m_AnchorsRestored = 0;
        }

        /// <summary>Shore-leave events since the last log line.</summary>
        private struct ShoreLeaveTotals
        {
            public int m_Recalled;
            public int m_Boarded;
            public int m_Stranded;
            public int m_LeftOtherWay;
            public int m_Redirected;
            public int m_Rehomed;
            public int m_RehomedAtTerminal;
        }

        private ShoreLeaveTotals m_Logged;

        /// <summary>
        /// Logs the last sweep's summary, on the same conditions as when the sweep logged it itself:
        /// every 8192 frames while anyone is still out, and at once when a sailing leaves people
        /// behind.
        ///
        /// Stranded is the number that says the return is not working: called back, never aboard,
        /// sent out of the city when the vessel sailed. The figures after it say which stage lost
        /// them — walking means the journey is not finishing in time, queued means the pathfinder has
        /// not answered, idle means the trip was dropped and nothing is bringing them back.
        ///
        /// Those figures come from classifying every recalled party, which the sweep only does with
        /// diagnostic logging on, so the full line is written only then. Without it, parties left
        /// behind are still reported, on a line of their own, because that is a real failure.
        /// </summary>
        private void ReportLastSweep()
        {
            if (m_SweepResults[(int)SweepResult.Ran] == 0)
            {
                return;
            }

            int R(SweepResult r) => m_SweepResults[(int)r];

            int recalled = R(SweepResult.Recalled);
            int boarded = R(SweepResult.Boarded);
            int stranded = R(SweepResult.Stranded);
            int leftOtherWay = R(SweepResult.LeftOtherWay);
            int walking = R(SweepResult.Walking);
            int queued = R(SweepResult.Queued);
            int idle = R(SweepResult.Idle);
            uint frame = (uint)R(SweepResult.Frame);

            m_SweepResults[(int)SweepResult.Ran] = 0;

            if (m_Diagnostics)
            {
                m_PartiesSwept += R(SweepResult.Swept);
                m_AnchorsRestored += R(SweepResult.AnchorsRestored);
            }

            bool periodic = walking + queued + idle > 0
                            && frame % 8192u < (uint)GetUpdateInterval(SystemUpdatePhase.GameSimulation);

            // The event counts are summed between lines rather than logged per sweep. Per sweep they
            // came out about once a second during a recall, and the game's logger reopens its file for
            // every line: at that rate, with other mods logging as well, it eventually failed to open it
            // and the next line crashed the game from inside Unity's native logging.
            m_Logged.m_Recalled += recalled;
            m_Logged.m_Boarded += boarded;
            m_Logged.m_Stranded += stranded;
            m_Logged.m_LeftOtherWay += leftOtherWay;
            m_Logged.m_Redirected += R(SweepResult.Redirected);
            m_Logged.m_Rehomed += R(SweepResult.Rehomed);
            m_Logged.m_RehomedAtTerminal += R(SweepResult.RehomedAtTerminal);

            if (!m_Diagnostics)
            {
                if (stranded > 0)
                {
                    ShoreLeaveTotals t = m_Logged;
                    m_Logged = default;

                    Mod.Log.Info(
                        $"Cruise shore leave: {t.m_Stranded} parties left behind when their ship sailed "
                        + $"({t.m_Recalled} recalled and {t.m_Boarded} aboard since the last line).");
                }

                return;
            }

            // Every 8192 frames while anyone is out, and at once when a sailing leaves people behind.
            if (periodic || stranded > 0)
            {
                ShoreLeaveTotals t = m_Logged;
                m_Logged = default;

                Mod.Log.Info(
                    $"Cruise shore leave since the last line: {t.m_Recalled} recalled, {t.m_Redirected} turned round "
                    + $"mid-errand, {t.m_Rehomed} put back where they were, {t.m_RehomedAtTerminal} at the terminal, "
                    + $"{t.m_Boarded} aboard, {t.m_Stranded} left behind, {t.m_LeftOtherWay} reached the sea by "
                    + $"another route; still ashore: {walking} walking, "
                    + $"{queued} queued ({R(SweepResult.AwaitingPath)} waiting on the pathfinder, "
                    + $"{R(SweepResult.BusyIndoors)} busy indoors, {R(SweepResult.NowhereAtAll)} nowhere), {idle} idle "
                    + $"(walking: {R(SweepResult.WalkingToShip)} bound for the ship, "
                    + $"{R(SweepResult.RidingOther)} riding another vehicle, {R(SweepResult.WalkingElsewhere)} elsewhere).");
            }
        }

        /// <summary>
        /// Writes where the last <see cref="kTimingReportUpdates"/> updates went, then starts again.
        /// Only with diagnostic logging on, which is also the only time the figures are gathered.
        ///
        /// Milliseconds per update, so the figures can be compared directly with a profiler capture's
        /// ms-per-frame for this system, plus the number of parties the sweeps had to walk, which is what
        /// the sweep costs scale with.
        /// </summary>
        private void ReportTimingIfDue()
        {
            if (!m_Diagnostics || m_TimedUpdates < kTimingReportUpdates)
            {
                return;
            }

            double ToMs(long ticks) =>
                ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / m_TimedUpdates;

            Mod.Log.Info(
                $"CruiseVoyage timing over {m_TimedUpdates} updates ({m_TimedSweeps} with sweeps), "
                + $"{m_LastPartiesAshore} parties ashore, {m_LastVehiclesWalked} vessels walked: "
                + $"serve ships {ToMs(m_TicksServeShips):0.000} ms (decisions and scheduling; the vessels are a job) "
                + $"(queue {ToMs(m_TicksQueue):0.000}, "
                + $"hold {ToMs(m_TicksHold):0.000}, loading {ToMs(m_TicksLoading):0.000}), "
                + $"waiting for jobs {ToMs(m_TicksWait):0.000} ms, "
                + $"schedule party sweep {ToMs(m_TicksReturnParties):0.000} ms (the sweep itself is a job, "
                + "and counts who is ashore), "
                + $"sweep terminals {ToMs(m_TicksSweepTerminals):0.000} ms; "
                + $"harbour anchors restored {m_AnchorsRestored} of {m_PartiesSwept} parties swept "
                + $"(~1/16 is the game's own 1024-frame reset) "
                + "(per update, averaged over all of them)");

            ResetTiming();
        }

        /// <summary>
        /// Who is aboard, by kind — the figure that says whether the pier kept its seats for the
        /// complement. Walked once per call, when it closes.
        /// </summary>
        private string ManifestBreakdown(Entity vehicle)
        {
            EnsureCreatureData();

            if (!m_PassengerBuffers.HasBuffer(vehicle))
            {
                return "manifest unavailable";
            }

            DynamicBuffer<Passenger> manifest = m_PassengerBuffers[vehicle];
            int cruise = 0, tourists = 0, residents = 0, other = 0;

            for (int i = 0; i < manifest.Length; i++)
            {
                Entity household = HouseholdOf(manifest[i].m_Passenger);

                if (household == Entity.Null)
                {
                    other++;
                }
                else if (m_CruisePassengers.HasComponent(household))
                {
                    cruise++;
                }
                else if (m_TouristHouseholds.HasComponent(household))
                {
                    tourists++;
                }
                else
                {
                    residents++;
                }
            }

            return $"aboard {manifest.Length}: {cruise} cruise passengers, {tourists} other tourists, "
                + $"{residents} residents, {other} unidentified";
        }

        /// <summary>
        /// Says what was in the ship's passenger buffer when it arrived carrying nobody.
        ///
        /// Two states look identical from the quayside and need different fixes:
        ///
        ///   buffer empty — nobody ever boarded. Note the buffer itself is not saved:
        ///     Game.Vehicles.Passenger is IEmptySerializable and
        ///     Game.Serialization.PassengerSystem:36-53 rebuilds it after load by walking every
        ///     entity with CurrentVehicle or CurrentTransport. Game.Creatures.CurrentVehicle *is*
        ///     serialized, so a properly boarded creature comes back — an empty buffer after a
        ///     reload therefore says the creature never had CurrentVehicle, not that the buffer
        ///     was lost.
        ///
        ///   buffer populated — people are aboard but none of them are ours, so the vessel is
        ///     carrying ordinary transit passengers and no cruise party came in on it.
        /// </summary>
        private void ReportEmptyDisembark(Entity vehicle)
        {
            EnsureCreatureData();

            int inBuffer = 0;
            int ours = 0;
            int missing = 0;

            if (m_PassengerBuffers.HasBuffer(vehicle))
            {
                DynamicBuffer<Passenger> manifest =
                    m_PassengerBuffers[vehicle];

                inBuffer = manifest.Length;

                for (int i = 0; i < manifest.Length; i++)
                {
                    Entity creature = manifest[i].m_Passenger;

                    if (creature == Entity.Null || !EntityManager.Exists(creature))
                    {
                        missing++;
                        continue;
                    }

                    if (IsCruiseCreature(creature))
                    {
                        ours++;
                    }
                }
            }

            Mod.Log.Warn(
                $"  passenger buffer holds {inBuffer} entries, {ours} of them this mod's, "
                + $"{missing} pointing at entities that no longer exist.");
        }

        /// <summary>Whether a creature belongs to one of this mod's cruise parties.</summary>
        private bool IsCruiseCreature(Entity creature)
        {
            EnsureCreatureData();

            if (!m_Residents.HasComponent(creature))
            {
                return false;
            }

            Entity citizen = m_Residents[creature].m_Citizen;

            if (citizen == Entity.Null
                || !EntityManager.Exists(citizen)
                || !m_HouseholdMembers.HasComponent(citizen))
            {
                return false;
            }

            Entity household = m_HouseholdMembers[citizen].m_Household;

            return household != Entity.Null
                   && EntityManager.Exists(household)
                   && m_CruisePassengers.HasComponent(household);
        }

        /// <summary>
        /// Writes out every stop on a cruise route and what the mod makes of it.
        ///
        /// Logged only when a ship arrives carrying nobody, because that has two very different
        /// causes and they are indistinguishable from the quayside: either the line never reaches a
        /// map edge, so there was nowhere to load — the game shows its own "Not connected to the
        /// Outside Connections" warning in that case — or it does reach one and this system failed
        /// to recognise it. The first is the player's to fix by redrawing the line; the second is
        /// mine. One line per stop settles which.
        /// </summary>
        private void LogRouteTopology(Entity vehicle)
        {
            if (!EntityManager.HasComponent<CurrentRoute>(vehicle))
            {
                return;
            }

            Entity route = EntityManager.GetComponentData<CurrentRoute>(vehicle).m_Route;

            if (route == Entity.Null
                || !EntityManager.Exists(route)
                || !EntityManager.HasBuffer<RouteWaypoint>(route))
            {
                Mod.Log.Warn("  cruise route has no waypoints at all.");
                return;
            }

            DynamicBuffer<RouteWaypoint> waypoints =
                EntityManager.GetBuffer<RouteWaypoint>(route, isReadOnly: true);

            int outsideConnections = 0;

            Mod.Log.Info($"  cruise route stops ({waypoints.Length} waypoints):");

            for (int i = 0; i < waypoints.Length; i++)
            {
                Entity waypoint = waypoints[i].m_Waypoint;

                if (waypoint == Entity.Null || !EntityManager.Exists(waypoint))
                {
                    Mod.Log.Info($"    [{i}] waypoint missing");
                    continue;
                }

                if (!EntityManager.HasComponent<Connected>(waypoint))
                {
                    Mod.Log.Info($"    [{i}] waypoint {waypoint.Index}: not connected to a stop");
                    continue;
                }

                Entity stop = EntityManager.GetComponentData<Connected>(waypoint).m_Connected;

                if (stop == Entity.Null || !EntityManager.Exists(stop))
                {
                    Mod.Log.Info($"    [{i}] waypoint {waypoint.Index}: stop missing");
                    continue;
                }

                Entity owner = EntityManager.HasComponent<Owner>(stop)
                    ? EntityManager.GetComponentData<Owner>(stop).m_Owner
                    : Entity.Null;

                bool isOutside =
                    EntityManager.HasComponent<Game.Objects.OutsideConnection>(stop)
                    || (owner != Entity.Null
                        && EntityManager.Exists(owner)
                        && EntityManager.HasComponent<Game.Objects.OutsideConnection>(owner));

                if (isOutside)
                {
                    outsideConnections++;
                }

                Mod.Log.Info(
                    $"    [{i}] stop {stop.Index}, owner {owner.Index}, "
                    + $"outside connection: {isOutside}, "
                    + $"boarding component: {EntityManager.HasComponent<BoardingVehicle>(stop)}");
            }

            if (outsideConnections == 0)
            {
                Mod.Log.Warn(
                    "  no stop on this cruise line is an outside connection, so there is nowhere "
                    + "to load passengers. Draw the line out to a sea connection at the map edge — "
                    + "the game shows the same thing as \"Not connected to the Outside "
                    + "Connections\" on the line panel.");
            }
        }

        /// <summary>
        /// Logs every held ship's hold on the first update after a load. The one measured early
        /// departure came in the first minute after one; this records the state it left from.
        /// Diagnostic logging only.
        /// </summary>
        private void ReportHoldsAfterLoad()
        {
            if (!m_ReportHoldsAfterLoad)
            {
                return;
            }

            m_ReportHoldsAfterLoad = false;

            if (!m_Diagnostics || m_ActiveCallQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            NativeArray<Entity> ships = m_ActiveCallQuery.ToEntityArray(Allocator.Temp);

            for (int i = 0; i < ships.Length; i++)
            {
                Entity vehicle = ships[i];
                Components.CruiseCall call =
                    EntityManager.GetComponentData<Components.CruiseCall>(vehicle);
                Game.Vehicles.PublicTransport transport =
                    EntityManager.GetComponentData<Game.Vehicles.PublicTransport>(vehicle);

                string path = EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle)
                    ? EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle).m_State.ToString()
                    : "none";
                string lane = EntityManager.HasComponent<Game.Vehicles.WatercraftCurrentLane>(vehicle)
                    ? EntityManager.GetComponentData<Game.Vehicles.WatercraftCurrentLane>(vehicle).m_LaneFlags.ToString()
                    : "none";
                Entity target = EntityManager.HasComponent<Target>(vehicle)
                    ? EntityManager.GetComponentData<Target>(vehicle).m_Target
                    : Entity.Null;

                Mod.Log.Info(
                    $"After load: cruise ship {vehicle.Index} on call at terminal {call.m_Terminal.Index} "
                    + $"(reboard {call.m_ReboardFrame}, now {m_SimulationSystem.frameIndex}): "
                    + $"state {transport.m_State}, departure {transport.m_DepartureFrame}, "
                    + $"path {path}, lane {lane}, target {target.Index}.");

                LogBoardingHolders(vehicle);
            }

            ships.Dispose();
        }

        /// <summary>
        /// Records, once per call, why the hold stopped applying.
        ///
        /// The previous version of this check could not fire at all. It was reached only after
        /// atOwnTerminal had been confirmed, and atOwnTerminal implies the Boarding flag is set,
        /// while the check itself required that flag to be clear — so a ship leaving early was
        /// silent, and the handover's account of this fault was written from an earlier build.
        ///
        /// There are four ways a vessel can leave a stop the mod has pushed m_DepartureFrame on, and
        /// each leaves a different fingerprint. Guessing between them costs a build-and-look round
        /// each; the readings below separate them in one:
        ///
        ///   BoardingVehicle no longer names the ship — StopBoarding:797-800 sets its flag from the
        ///     stop, and when that flag is false the departure-frame test at :807 is skipped
        ///     entirely and :850 clears Boarding regardless of the hold. The hold never applied.
        ///     BoardingVehicleSystem nulls that field on every stop in the city whenever any
        ///     waypoint is Updated or Deleted, which would explain why this is intermittent.
        ///
        ///   PathOwner failed, or the target no longer exists — the forced stop at :255-259, which
        ///     passes forcedStop: true and skips the whole departure-frame block.
        ///
        ///   Lane flags without EndOfPath|EndReached — the forced stop at :316-318, same bypass,
        ///     reached because the vessel is no longer at the end of its path.
        ///
        ///   m_DepartureFrame below the reboard frame — BeginBoarding:388 overwrote the hold and
        ///     this system's next scan had not yet put it back.
        /// </summary>
        private void ReportEscape(
            Entity vehicle,
            ref Components.CruiseCall call,
            uint frame,
            VesselObservation seen)
        {
            if (call.m_Escaped != 0)
            {
                return;
            }

            call.m_Escaped = 1;
            EntityManager.SetComponentData(vehicle, call);

            Mod.Log.Warn(
                $"Cruise ship {vehicle.Index} left terminal {call.m_Terminal.Index} before shore "
                + $"leave ended (frame {frame} of {call.m_ReboardFrame}). Passengers ashore will "
                + "still depart on schedule.");

            Mod.Log.Warn(
                $"  state {seen.m_State}, departure frame {seen.m_DepartureFrame} "
                + $"(hold wanted {call.m_ReboardFrame}), "
                + $"alongside: {seen.m_Alongside}"
                + (seen.m_Alongside ? $" at stop {seen.m_Stop.Index}, not terminal {call.m_Terminal.Index}" : ""));

            if (seen.m_HasPathOwner)
            {
                Mod.Log.Warn($"  path owner {seen.m_PathState}");
            }

            if (seen.m_HasLane)
            {
                Mod.Log.Warn($"  lane flags {seen.m_LaneFlags}");
            }

            Mod.Log.Warn($"  target {seen.m_Target.Index}, exists: {seen.m_TargetExists}");

            LogBoardingHolders(vehicle);
        }

        /// <summary>
        /// Writes out which vessel each stop on this ship's route currently admits.
        ///
        /// BoardingVehicle is the single condition StopBoarding's hold is gated on, and it lives on
        /// the stop rather than the waypoint — the trap the notes already record. One line per stop
        /// says whether the ship lost its claim on the quay, and if so who holds it now.
        /// </summary>
        private void LogBoardingHolders(Entity vehicle)
        {
            if (!EntityManager.HasComponent<CurrentRoute>(vehicle))
            {
                return;
            }

            Entity route = EntityManager.GetComponentData<CurrentRoute>(vehicle).m_Route;

            if (route == Entity.Null
                || !EntityManager.Exists(route)
                || !EntityManager.HasBuffer<RouteWaypoint>(route))
            {
                return;
            }

            DynamicBuffer<RouteWaypoint> waypoints =
                EntityManager.GetBuffer<RouteWaypoint>(route, isReadOnly: true);

            for (int i = 0; i < waypoints.Length; i++)
            {
                Entity waypoint = waypoints[i].m_Waypoint;

                if (waypoint == Entity.Null
                    || !EntityManager.Exists(waypoint)
                    || !EntityManager.HasComponent<Connected>(waypoint))
                {
                    continue;
                }

                Entity connected = EntityManager.GetComponentData<Connected>(waypoint).m_Connected;

                if (connected == Entity.Null || !EntityManager.Exists(connected))
                {
                    continue;
                }

                Entity holder = EntityManager.HasComponent<BoardingVehicle>(connected)
                    ? EntityManager.GetComponentData<BoardingVehicle>(connected).m_Vehicle
                    : Entity.Null;

                // WaitingPassengers is the queue the game keeps at a stop, and it is the number
                // that settles whether anyone can board at the map edge at all. It lives on the
                // *waypoint*, and TransportLinePrefab:87-90 only adds it when the line is a
                // passenger line — so its absence and its being zero mean different things, and
                // both are reported.
                string waiting = "no WaitingPassengers component";

                if (EntityManager.HasComponent<WaitingPassengers>(waypoint))
                {
                    WaitingPassengers queue =
                        EntityManager.GetComponentData<WaitingPassengers>(waypoint);

                    waiting = $"{queue.m_Count} waiting, avg wait {queue.m_AverageWaitingTime}";
                }

                Mod.Log.Warn(
                    $"  waypoint [{i}] {waypoint.Index} stop {connected.Index}: boarding vehicle {holder.Index}"
                    + (holder == vehicle ? " (ours)" : holder == Entity.Null ? " (none)" : "")
                    + $", {waiting}");
            }
        }
    }
}
