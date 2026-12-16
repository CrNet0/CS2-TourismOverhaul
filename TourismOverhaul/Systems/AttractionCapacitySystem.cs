using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Random = Unity.Mathematics.Random;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Stops sightseeing trips filling a park or attraction past its visitor capacity, and lets
    /// sightseers leave the one they are standing in.
    ///
    /// HOW A SIGHTSEEING TRIP WORKS
    ///
    /// A tourist that rolls LeisureType.Attractions puts its whole household into a meeting
    /// (AddMeetingSystem). The first attendee searches for an attraction (TripNeededSystem, purpose
    /// VisitAttractions) and the answer becomes the meeting's target, which the rest then travel
    /// to. While the meeting lasts, CitizenBehaviorSystem.AttendMeeting answers for every attendee,
    /// so none of them sleeps, shops or goes anywhere else.
    ///
    /// TWO DEFECTS IN THE GAME
    ///
    ///   1. The search has no capacity. SetupAttractionJob offers every attraction at
    ///      -100 x attractiveness x random and the cheapest, travel included, wins. The leisure
    ///      search rejects a full park; this one has no idea it is full.
    ///      AttractionCrowdingSystem takes appeal off a full place, but appeal is only weighed
    ///      against travel, so a packed park beside the hotels kept winning.
    ///   2. The search also offers the building the tourist is already in, for no travel at all.
    ///      TripNeededSystem then treats the trip as arrived and drops it without giving the
    ///      meeting a target (:1015-1029). The meeting is still waiting, so the same attendee
    ///      searches again, and the household is held at that park until another attraction
    ///      happens to outscore it or its stay runs out. A search that finds nothing at all loops
    ///      in the same way.
    ///
    /// Together they pile visitors into a few parks while others stand empty.
    ///
    /// WHAT THIS DOES
    ///
    /// It reads each search's answer just before TripNeededSystem does. An attraction with room is
    /// left alone and places are held for the party. One that is full, or where the party already
    /// is, is refused: the answer is cleared, which TripNeededSystem handles as a search that found
    /// nothing, and the meeting is given another attraction with room instead, picked at random by
    /// appeal and nearness. The attendees then travel to it exactly as they follow any meeting
    /// target. With no room anywhere the meeting is ended, and the household goes back to
    /// sleeping, shopping and the game's other leisure.
    ///
    /// Counts are rebuilt every 256 frames from who is there and who is on the way, and places held
    /// in between are added as they are given out, so a burst of searches cannot overshoot.
    ///
    /// The limit is the game's own capacity, VisitorCapacitySystem's factor included. Ordinary
    /// leisure trips are the game's own and may still take a place past it, up to the game's hard
    /// cap. EnableAttractionCrowding off removes the limit but not the fix for the second defect.
    /// Nothing here is saved and nothing needs undoing.
    /// </summary>
    public partial class AttractionCapacitySystem : GameSystemBase
    {
        /// <summary>Updates between count rebuilds: 16 x 16 frames.</summary>
        private const int kRebuildUpdates = 16;

        /// <summary>Updates between log lines, with diagnostic logging on: 16,384 frames.</summary>
        private const int kLogUpdates = 1024;

        /// <summary>Metres at which distance halves an attraction's odds of being the replacement.</summary>
        private const float kHalfDistance = 2000f;

        private const int kRefusedFull = 0;
        private const int kRefusedAlreadyThere = 1;
        private const int kNowhereElse = 2;
        private const int kFoundNothing = 3;
        private const int kNoRoute = 4;
        private const int kStatCount = 5;

        private EntityQuery m_AttractionQuery;
        private EntityQuery m_MeetingQuery;
        private EntityQuery m_SearchQuery;
        private EntityQuery m_EconomyParametersQuery;

        private VisitorRegistrationSystem m_Registration;

        private NativeList<Attraction> m_Attractions;
        private NativeHashMap<Entity, int> m_Index;
        private NativeArray<int> m_Stats;

        /// <summary>The last job touching the containers above.</summary>
        private JobHandle m_LastJob;

        private int m_UpdatesSinceRebuild = kRebuildUpdates;
        private int m_UpdatesSinceLog;

        internal struct Attraction
        {
            public Entity m_Building;
            public float3 m_Position;
            public int m_Appeal;

            /// <summary>Visitors there, on the way, or given a place since the last rebuild.</summary>
            public int m_Visitors;
            public int m_Capacity;

            /// <summary>It keeps a visitor list, so those listed are in m_Visitors already.</summary>
            public bool m_Listed;

            /// <summary>Open and on a road, so it can be offered to a party refused elsewhere.</summary>
            public bool m_Offered;

            /// <summary>An empty place takes a party of any size, or a tiny one would never open.</summary>
            public bool HasRoom(int party) => m_Visitors <= 0 || m_Visitors + party <= m_Capacity;
        }

        /// <summary>TripNeededSystem's interval, and registered before it, so both run in one frame.</summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Registration = World.GetOrCreateSystemManaged<VisitorRegistrationSystem>();
            m_Attractions = new NativeList<Attraction>(256, Allocator.Persistent);
            m_Index = new NativeHashMap<Entity, int>(256, Allocator.Persistent);
            m_Stats = new NativeArray<int>(kStatCount, Allocator.Persistent);

            // The buildings CitizenPathfindSetup's attraction search offers.
            m_AttractionQuery = GetEntityQuery(
                ComponentType.ReadOnly<Building>(),
                ComponentType.ReadOnly<AttractivenessProvider>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Transform>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Destroyed>(),
                ComponentType.Exclude<Temp>());

            m_MeetingQuery = GetEntityQuery(
                ComponentType.ReadOnly<CoordinatedMeeting>(),
                ComponentType.ReadOnly<CoordinatedMeetingAttendee>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            // TripNeededSystem's own citizens, narrowed to those in a meeting with a search out.
            m_SearchQuery = GetEntityQuery(
                ComponentType.ReadOnly<Citizen>(),
                ComponentType.ReadOnly<TripNeeded>(),
                ComponentType.ReadOnly<CurrentBuilding>(),
                ComponentType.ReadOnly<AttendingMeeting>(),
                ComponentType.ReadWrite<Target>(),
                ComponentType.ReadWrite<PathInformation>(),
                ComponentType.Exclude<TravelPurpose>(),
                ComponentType.Exclude<EngagedInActivity>(),
                ComponentType.Exclude<Game.Companies.ResourceBuyer>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_EconomyParametersQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();

            if (m_Attractions.IsCreated)
            {
                m_Attractions.Dispose();
            }

            if (m_Index.IsCreated)
            {
                m_Index.Dispose();
            }

            if (m_Stats.IsCreated)
            {
                m_Stats.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Entries name buildings in the old world.
            m_LastJob.Complete();
            m_LastJob = default;
            m_Attractions.Clear();
            m_Index.Clear();
            m_UpdatesSinceRebuild = kRebuildUpdates;
        }

        /// <summary>
        /// Every attraction with its visitors and capacity, and its position in the list. Read them
        /// only in a job scheduled after <paramref name="dependency"/>, and hand that job back
        /// through <see cref="AddReader"/>.
        /// </summary>
        internal void GetAttractions(out NativeList<Attraction> attractions,
            out NativeHashMap<Entity, int> index, out JobHandle dependency)
        {
            attractions = m_Attractions;
            index = m_Index;
            dependency = m_LastJob;
        }

        internal void AddReader(JobHandle reader)
        {
            m_LastJob = JobHandle.CombineDependencies(m_LastJob, reader);
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null)
            {
                return;
            }

            Log(settings);

            if (++m_UpdatesSinceRebuild >= kRebuildUpdates)
            {
                m_UpdatesSinceRebuild = 0;
                ScheduleRebuild(settings.EnableAttractionCrowding);
            }

            if (m_SearchQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            JobHandle job = JobChunkExtensions.Schedule(new CheckJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_TripType = GetBufferTypeHandle<TripNeeded>(isReadOnly: true),
                m_CurrentBuildingType = GetComponentTypeHandle<CurrentBuilding>(isReadOnly: true),
                m_AttendingMeetingType = GetComponentTypeHandle<AttendingMeeting>(isReadOnly: true),
                m_TargetType = GetComponentTypeHandle<Target>(),
                m_PathInformationType = GetComponentTypeHandle<PathInformation>(),
                m_Attendees = GetBufferLookup<CoordinatedMeetingAttendee>(isReadOnly: true),
                m_Transforms = GetComponentLookup<Transform>(isReadOnly: true),
                m_Meetings = GetComponentLookup<CoordinatedMeeting>(),
                m_Attractions = m_Attractions,
                m_Index = m_Index,
                m_Stats = m_Stats,
                m_RandomSeed = RandomSeed.Next()
            }, m_SearchQuery, JobHandle.CombineDependencies(Dependency, m_LastJob));

            Dependency = job;
            m_LastJob = job;
        }

        private void ScheduleRebuild(bool limited)
        {
            NativeHashMap<Entity, int> sightseers = m_Registration.GetUnlistedSightseers(out JobHandle registered);
            float mixedRent = m_EconomyParametersQuery.IsEmptyIgnoreFilter
                ? 0f
                : m_EconomyParametersQuery.GetSingleton<EconomyParameterData>().m_MixedBuildingCompanyRentPercentage;

            JobHandle cleared = new ClearJob
            {
                m_Attractions = m_Attractions,
                m_Index = m_Index
            }.Schedule(m_LastJob);

            JobHandle gathered = JobChunkExtensions.Schedule(new GatherJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_BuildingType = GetComponentTypeHandle<Building>(isReadOnly: true),
                m_ProviderType = GetComponentTypeHandle<AttractivenessProvider>(isReadOnly: true),
                m_PrefabType = GetComponentTypeHandle<PrefabRef>(isReadOnly: true),
                m_TransformType = GetComponentTypeHandle<Transform>(isReadOnly: true),
                m_Occupancy = AttractionOccupancy.Create(this, sightseers, mixedRent),
                m_Limited = limited,
                m_Attractions = m_Attractions,
                m_Index = m_Index
            }, m_AttractionQuery, JobHandle.CombineDependencies(Dependency, cleared, registered));

            m_Registration.AddSightseerReader(gathered);

            JobHandle counted = JobChunkExtensions.Schedule(new CountInboundJob
            {
                m_MeetingType = GetComponentTypeHandle<CoordinatedMeeting>(isReadOnly: true),
                m_AttendeeType = GetBufferTypeHandle<CoordinatedMeetingAttendee>(isReadOnly: true),
                m_CurrentBuildings = GetComponentLookup<CurrentBuilding>(isReadOnly: true),
                m_CurrentVisits = GetComponentLookup<CurrentVisit>(isReadOnly: true),
                m_Attractions = m_Attractions,
                m_Index = m_Index
            }, m_MeetingQuery, gathered);

            Dependency = counted;
            m_LastJob = counted;
        }

        private void Log(TourismOverhaulSetting settings)
        {
            if (++m_UpdatesSinceLog < kLogUpdates)
            {
                return;
            }

            m_UpdatesSinceLog = 0;
            m_LastJob.Complete();

            if (settings.DiagnosticLogging)
            {
                int full = 0;
                int busiest = -1;

                for (int i = 0; i < m_Attractions.Length; i++)
                {
                    full += m_Attractions[i].HasRoom(1) ? 0 : 1;

                    if (busiest < 0 || m_Attractions[i].m_Visitors > m_Attractions[busiest].m_Visitors)
                    {
                        busiest = i;
                    }
                }

                Mod.Log.Info($"Attraction capacity: {full} of {m_Attractions.Length} attractions full"
                    + (busiest < 0
                        ? string.Empty
                        : $", busiest {m_Attractions[busiest].m_Building.Index} with "
                          + $"{m_Attractions[busiest].m_Visitors} there or on the way, room for "
                          + $"{m_Attractions[busiest].m_Capacity}")
                    + $"; since the last line {m_Stats[kRefusedFull]} sightseeing parties were refused a full "
                    + $"place and {m_Stats[kRefusedAlreadyThere]} were moved on from where they already "
                    + $"were, {m_Stats[kNowhereElse]} of them with nowhere else to go, and "
                    + $"{m_Stats[kFoundNothing]} searches found no attraction. {m_Stats[kNoRoute]} visitors had no "
                    + $"route to the place their party chose.");
            }

            for (int i = 0; i < m_Stats.Length; i++)
            {
                m_Stats[i] = 0;
            }
        }

        [BurstCompile]
        private struct ClearJob : IJob
        {
            public NativeList<Attraction> m_Attractions;
            public NativeHashMap<Entity, int> m_Index;

            public void Execute()
            {
                m_Attractions.Clear();
                m_Index.Clear();
            }
        }

        /// <summary>Lists every attraction with its capacity and the visitors it has now.</summary>
        [BurstCompile]
        private struct GatherJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<Building> m_BuildingType;
            [ReadOnly] public ComponentTypeHandle<AttractivenessProvider> m_ProviderType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public ComponentTypeHandle<Transform> m_TransformType;
            public AttractionOccupancy m_Occupancy;
            public bool m_Limited;

            public NativeList<Attraction> m_Attractions;
            public NativeHashMap<Entity, int> m_Index;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<Building> buildings = chunk.GetNativeArray(ref m_BuildingType);
                NativeArray<AttractivenessProvider> providers = chunk.GetNativeArray(ref m_ProviderType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                NativeArray<Transform> transforms = chunk.GetNativeArray(ref m_TransformType);

                for (int i = 0; i < entities.Length; i++)
                {
                    m_Occupancy.Read(entities[i], prefabs[i].m_Prefab, out int visitors, out int capacity);

                    m_Index[entities[i]] = m_Attractions.Length;
                    m_Attractions.Add(new Attraction
                    {
                        m_Building = entities[i],
                        m_Position = transforms[i].m_Position,
                        m_Appeal = providers[i].m_Attractiveness,
                        m_Visitors = visitors,
                        m_Capacity = m_Limited ? capacity : int.MaxValue / 2,
                        m_Listed = m_Occupancy.HasVisitorList(entities[i]),
                        m_Offered = buildings[i].m_RoadEdge != Entity.Null
                            && !BuildingUtils.CheckOption(buildings[i], BuildingOption.Inactive)
                    });
                }
            }
        }

        /// <summary>
        /// Adds the sightseers heading for each attraction. Those there already are in its count:
        /// on its list, or, where it keeps none, in VisitorRegistrationSystem's tally.
        /// </summary>
        [BurstCompile]
        private struct CountInboundJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<CoordinatedMeeting> m_MeetingType;
            [ReadOnly] public BufferTypeHandle<CoordinatedMeetingAttendee> m_AttendeeType;
            [ReadOnly] public ComponentLookup<CurrentBuilding> m_CurrentBuildings;
            [ReadOnly] public ComponentLookup<CurrentVisit> m_CurrentVisits;

            public NativeList<Attraction> m_Attractions;
            [ReadOnly] public NativeHashMap<Entity, int> m_Index;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<CoordinatedMeeting> meetings = chunk.GetNativeArray(ref m_MeetingType);
                BufferAccessor<CoordinatedMeetingAttendee> attendees = chunk.GetBufferAccessor(ref m_AttendeeType);

                for (int i = 0; i < meetings.Length; i++)
                {
                    CoordinatedMeeting meeting = meetings[i];

                    if (meeting.m_Status == MeetingStatus.Done
                        || !m_Index.TryGetValue(meeting.m_Target, out int slot))
                    {
                        continue;
                    }

                    Attraction attraction = m_Attractions[slot];
                    DynamicBuffer<CoordinatedMeetingAttendee> party = attendees[i];

                    for (int j = 0; j < party.Length; j++)
                    {
                        if (!IsCounted(party[j].m_Attendee, in attraction))
                        {
                            attraction.m_Visitors++;
                        }
                    }

                    m_Attractions[slot] = attraction;
                }
            }

            private bool IsCounted(Entity citizen, in Attraction attraction) =>
                m_CurrentBuildings.TryGetComponent(citizen, out CurrentBuilding current)
                && current.m_CurrentBuilding == attraction.m_Building
                && (!attraction.m_Listed
                    || (m_CurrentVisits.HasComponent(citizen) && m_CurrentVisits.IsComponentEnabled(citizen)));
        }

        /// <summary>
        /// Holds places for each sightseeing party whose search has just been answered, or sends it
        /// elsewhere. Single-threaded, so no two parties are given the same place.
        /// </summary>
        [BurstCompile]
        private struct CheckJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public BufferTypeHandle<TripNeeded> m_TripType;
            [ReadOnly] public ComponentTypeHandle<CurrentBuilding> m_CurrentBuildingType;
            [ReadOnly] public ComponentTypeHandle<AttendingMeeting> m_AttendingMeetingType;
            public ComponentTypeHandle<Target> m_TargetType;
            public ComponentTypeHandle<PathInformation> m_PathInformationType;
            [ReadOnly] public BufferLookup<CoordinatedMeetingAttendee> m_Attendees;
            [ReadOnly] public ComponentLookup<Transform> m_Transforms;
            public ComponentLookup<CoordinatedMeeting> m_Meetings;

            public NativeList<Attraction> m_Attractions;
            [ReadOnly] public NativeHashMap<Entity, int> m_Index;
            public NativeArray<int> m_Stats;
            public RandomSeed m_RandomSeed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<Entity> citizens = chunk.GetNativeArray(m_EntityType);
                BufferAccessor<TripNeeded> trips = chunk.GetBufferAccessor(ref m_TripType);
                NativeArray<CurrentBuilding> buildings = chunk.GetNativeArray(ref m_CurrentBuildingType);
                NativeArray<AttendingMeeting> attending = chunk.GetNativeArray(ref m_AttendingMeetingType);
                NativeArray<Target> targets = chunk.GetNativeArray(ref m_TargetType);
                NativeArray<PathInformation> paths = chunk.GetNativeArray(ref m_PathInformationType);
                Random random = m_RandomSeed.GetRandom(unfilteredChunkIndex);

                for (int i = 0; i < citizens.Length; i++)
                {
                    PathInformation path = paths[i];

                    if ((path.m_State & PathFlags.Pending) != 0 || trips[i].Length == 0
                        || trips[i][0].m_Purpose != Game.Citizens.Purpose.VisitAttractions)
                    {
                        continue;
                    }

                    Entity named = trips[i][0].m_TargetAgent;
                    Entity meetingEntity = attending[i].m_Meeting;
                    bool hasMeeting = m_Meetings.TryGetComponent(meetingEntity, out CoordinatedMeeting meeting);

                    if (named != Entity.Null)
                    {
                        // On the way to the place the meeting chose, and there is no route to it. The
                        // replacement below is not known to be reachable, as a search's answer is, and
                        // a meeting waits for every attendee, so it would wait until their stay ended.
                        // Without a Target, TripNeededSystem drops the trip.
                        if (path.m_Destination == Entity.Null && hasMeeting && meeting.m_Target == named)
                        {
                            m_Stats[kNoRoute]++;
                            meeting.m_Status = MeetingStatus.Done;
                            m_Meetings[meetingEntity] = meeting;
                            targets[i] = default;
                        }

                        continue;
                    }

                    // An answered search for any attraction. Only the first attendee's is used
                    // (TripNeededSystem:1353-1361).
                    if (!hasMeeting || targets[i].m_Target != Entity.Null
                        || meeting.m_Status != MeetingStatus.Waiting || meeting.m_Target != Entity.Null
                        || !m_Attendees.TryGetBuffer(meetingEntity, out DynamicBuffer<CoordinatedMeetingAttendee> party)
                        || party.Length == 0 || party[0].m_Attendee != citizens[i])
                    {
                        continue;
                    }

                    if (path.m_Destination == Entity.Null)
                    {
                        // Nothing reachable. TripNeededSystem clears the search up by itself.
                        m_Stats[kFoundNothing]++;
                        meeting.m_Status = MeetingStatus.Done;
                        m_Meetings[meetingEntity] = meeting;
                        continue;
                    }

                    Entity here = buildings[i].m_CurrentBuilding;
                    bool alreadyThere = path.m_Destination == here;

                    if (!alreadyThere)
                    {
                        // Built since the last rebuild, so not known to be full.
                        if (!m_Index.TryGetValue(path.m_Destination, out int slot))
                        {
                            continue;
                        }

                        if (m_Attractions[slot].HasRoom(party.Length))
                        {
                            Hold(slot, party.Length);
                            continue;
                        }
                    }

                    m_Stats[alreadyThere ? kRefusedAlreadyThere : kRefusedFull]++;

                    int other = PickOther(here, party.Length, ref random);

                    if (other >= 0)
                    {
                        Hold(other, party.Length);
                        meeting.m_Target = m_Attractions[other].m_Building;
                    }
                    else
                    {
                        m_Stats[kNowhereElse]++;
                        meeting.m_Status = MeetingStatus.Done;
                    }

                    m_Meetings[meetingEntity] = meeting;

                    // TripNeededSystem drops the trip and the search, as for one that found nothing.
                    path.m_Destination = Entity.Null;
                    paths[i] = path;
                }
            }

            private void Hold(int slot, int party)
            {
                Attraction attraction = m_Attractions[slot];
                attraction.m_Visitors += party;
                m_Attractions[slot] = attraction;
            }

            /// <summary>An attraction with room, at odds of its appeal times its nearness, or -1.</summary>
            private int PickOther(Entity here, int party, ref Random random)
            {
                bool placed = m_Transforms.TryGetComponent(here, out Transform transform);
                float total = 0f;
                int picked = -1;

                for (int i = 0; i < m_Attractions.Length; i++)
                {
                    Attraction attraction = m_Attractions[i];

                    // One without a transform was demolished since the last rebuild.
                    if (!attraction.m_Offered || attraction.m_Appeal <= 0 || attraction.m_Building == here
                        || !attraction.HasRoom(party) || !m_Transforms.HasComponent(attraction.m_Building))
                    {
                        continue;
                    }

                    float weight = attraction.m_Appeal;

                    if (placed)
                    {
                        weight /= 1f + math.distancesq(transform.m_Position, attraction.m_Position)
                            / (kHalfDistance * kHalfDistance);
                    }

                    total += weight;

                    if (random.NextFloat(total) < weight)
                    {
                        picked = i;
                    }
                }

                return picked;
            }
        }
    }
}
