using Game;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// One table of the city's outside connections as arrivals see them: which ways in each can
    /// deliver a visitor by, where that visitor really enters the city, and whether the cruise
    /// line has the connection to itself.
    ///
    /// The spawner (TouristDemandSystem, every 256 frames), the arrival split
    /// (TouristRoutingSystem, every 1024) and the target search (TouristTargetSearchSystem, every
    /// 64) each used to work this out for themselves through ArrivalConnections, which walks every
    /// connection's sub-objects and the routes at its stops through EntityManager. The answer moves
    /// only when the player draws or deletes a line, or the map's connections change, so it is
    /// built here once and read by all three.
    ///
    /// Rebuilt on read, at most every 1024 frames, and at once whenever the set of outside
    /// connections changes (their chunk order version moves, which also covers a load). A line
    /// drawn to a connection therefore takes up to 1024 frames, a few in-game minutes, to open it
    /// to arrivals — the cadence the arrival split always had.
    ///
    /// The cruise flag is the exception and is refreshed on every read. It is a set lookup in
    /// CruiseVoyageSystem, which reviews its line every 16 frames, and an ordinary visitor set down
    /// at the cruise line's connection would queue for the ship.
    ///
    /// Not registered for update: it has no work of its own, only answers when asked, always on
    /// the main thread of whichever system is updating.
    /// </summary>
    public partial class ArrivalConnectionCache : GameSystemBase
    {
        /// <summary>One outside connection, as the arrival systems need it.</summary>
        public struct Entry
        {
            public Entity m_Connection;

            /// <summary>The ways in a passenger can actually use now; see ArrivalConnections.</summary>
            public OutsideConnectionTransferType m_Usable;

            /// <summary>The ways in the connection's prefab declares, served or not.</summary>
            public OutsideConnectionTransferType m_Declared;

            /// <summary>
            /// The city-side stop of a line serving a usable rail, air or sea connection, or
            /// Entity.Null where the connection itself is the way in (road) or nothing serves it.
            /// </summary>
            public Entity m_EntryStop;

            /// <summary>Where an arrival here comes into the city: the entry stop, else the connection.</summary>
            public float3 m_Position;

            public bool m_HasPosition;

            /// <summary>Whether the cruise line calls here, which keeps ordinary arrivals away.</summary>
            public bool m_ServesCruiseLine;
        }

        /// <summary>Frames between rebuilds while nothing structural changes.</summary>
        private const uint kRefreshFrames = 1024;

        private EntityQuery m_OutsideConnectionQuery;
        private SimulationSystem m_SimulationSystem;
        private CruiseVoyageSystem m_CruiseSystem;

        /// <summary>The table, sorted by entity index so a rebuild can be compared with the last.</summary>
        private NativeList<Entry> m_Entries;
        private NativeList<Entry> m_Previous;

        private bool m_Built;
        private uint m_BuiltFrame;
        private int m_OrderVersion;

        /// <summary>
        /// Raised whenever the table's content changes, so a reader can rebuild what it derives
        /// from it, a log line say, only then.
        /// </summary>
        public int Version { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();

            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();

            // Mirrors TouristSpawnSystem.m_OutsideConnectionQuery, so this is the set of
            // connections the native spawner would search.
            m_OutsideConnectionQuery = GetEntityQuery(
                ComponentType.ReadOnly<Game.Objects.OutsideConnection>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Game.Objects.ElectricityOutsideConnection>(),
                ComponentType.Exclude<Game.Objects.WaterPipeOutsideConnection>(),
                ComponentType.Exclude<Temp>(),
                ComponentType.Exclude<Deleted>());

            m_Entries = new NativeList<Entry>(16, Allocator.Persistent);
            m_Previous = new NativeList<Entry>(16, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            m_Entries.Dispose();
            m_Previous.Dispose();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
        }

        /// <summary>
        /// The current table, rebuilt first if it is due. Read it straight away and do not keep
        /// it: the array is only valid until the next call.
        /// </summary>
        public NativeArray<Entry> GetEntries()
        {
            uint frame = m_SimulationSystem.frameIndex;
            int orderVersion = EntityManager.GetComponentOrderVersion<Game.Objects.OutsideConnection>();

            // frame < m_BuiltFrame is a load of a city whose clock is behind the last one.
            if (!m_Built
                || orderVersion != m_OrderVersion
                || frame < m_BuiltFrame
                || frame - m_BuiltFrame >= kRefreshFrames)
            {
                Rebuild();
                m_Built = true;
                m_BuiltFrame = frame;
                m_OrderVersion = orderVersion;
            }

            RefreshCruiseFlags();
            return m_Entries.AsArray();
        }

        /// <summary>The entry for a connection, if the table has one.</summary>
        public bool TryGetEntry(Entity connection, out Entry entry)
        {
            NativeArray<Entry> entries = GetEntries();

            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].m_Connection == connection)
                {
                    entry = entries[i];
                    return true;
                }
            }

            entry = default;
            return false;
        }

        private void Rebuild()
        {
            // Kept so the new table can be compared with it.
            (m_Previous, m_Entries) = (m_Entries, m_Previous);
            m_Entries.Clear();

            NativeArray<Entity> connections = m_OutsideConnectionQuery.ToEntityArray(Allocator.Temp);

            // Sorted, so the table, and the log line read from it, is the same whatever order the
            // query hands the connections back in.
            connections.Sort(new EntityIndexComparer());

            for (int i = 0; i < connections.Length; i++)
            {
                Entity connection = connections[i];

                Entry entry = new Entry
                {
                    m_Connection = connection,
                    m_Usable = ArrivalConnections.UsableTypes(
                        EntityManager, connection, out OutsideConnectionTransferType declared),
                    m_Declared = declared,
                };

                if (entry.m_Usable != OutsideConnectionTransferType.None)
                {
                    entry.m_EntryStop = ArrivalConnections.CityEntryStop(EntityManager, connection, declared);
                    entry.m_HasPosition = TryGetPosition(
                        entry.m_EntryStop != Entity.Null ? entry.m_EntryStop : connection,
                        out entry.m_Position);
                }

                m_Entries.Add(entry);
            }

            connections.Dispose();

            // The cruise flags are carried over so RefreshCruiseFlags compares like with like.
            CopyCruiseFlags();

            if (!SameConnections())
            {
                Version++;
            }
        }

        /// <summary>Takes each connection's last-known cruise flag from the previous table.</summary>
        private void CopyCruiseFlags()
        {
            for (int i = 0; i < m_Entries.Length; i++)
            {
                for (int j = 0; j < m_Previous.Length; j++)
                {
                    if (m_Previous[j].m_Connection == m_Entries[i].m_Connection)
                    {
                        Entry entry = m_Entries[i];
                        entry.m_ServesCruiseLine = m_Previous[j].m_ServesCruiseLine;
                        m_Entries[i] = entry;
                        break;
                    }
                }
            }
        }

        private bool SameConnections()
        {
            if (m_Entries.Length != m_Previous.Length)
            {
                return false;
            }

            for (int i = 0; i < m_Entries.Length; i++)
            {
                Entry a = m_Entries[i];
                Entry b = m_Previous[i];

                if (a.m_Connection != b.m_Connection
                    || a.m_Usable != b.m_Usable
                    || a.m_Declared != b.m_Declared
                    || a.m_EntryStop != b.m_EntryStop
                    || a.m_HasPosition != b.m_HasPosition
                    || math.any(a.m_Position != b.m_Position))
                {
                    return false;
                }
            }

            return true;
        }

        private void RefreshCruiseFlags()
        {
            if (m_CruiseSystem == null)
            {
                m_CruiseSystem = World.GetExistingSystemManaged<CruiseVoyageSystem>();
            }

            bool changed = false;

            for (int i = 0; i < m_Entries.Length; i++)
            {
                Entry entry = m_Entries[i];
                bool serves = m_CruiseSystem != null && m_CruiseSystem.ServesCruiseLine(entry.m_Connection);

                if (serves != entry.m_ServesCruiseLine)
                {
                    entry.m_ServesCruiseLine = serves;
                    m_Entries[i] = entry;
                    changed = true;
                }
            }

            if (changed)
            {
                Version++;
            }
        }

        /// <summary>
        /// Where an entry point stands. A rail stop or an object connection carries a Transform; a
        /// road connection is a road node at the map edge and carries its position on the Node
        /// instead — reading only the Transform left every road arrival out of the booking.
        /// </summary>
        private bool TryGetPosition(Entity entity, out float3 position)
        {
            if (EntityManager.HasComponent<Game.Objects.Transform>(entity))
            {
                position = EntityManager.GetComponentData<Game.Objects.Transform>(entity).m_Position;
                return true;
            }

            if (EntityManager.HasComponent<Game.Net.Node>(entity))
            {
                position = EntityManager.GetComponentData<Game.Net.Node>(entity).m_Position;
                return true;
            }

            position = default;
            return false;
        }

        /// <summary>Orders entities by index, for a stable table.</summary>
        private struct EntityIndexComparer : System.Collections.Generic.IComparer<Entity>
        {
            public int Compare(Entity x, Entity y) => x.Index.CompareTo(y.Index);
        }
    }
}
