using System.Collections.Generic;
using Colossal.Logging;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Routes;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace AutoBusLines
{
    internal static class BusStopBikeLanePreserverState
    {
        public struct HiddenSubObjectEntry
        {
            public Entity Edge;
            public Entity SubObject;
        }

        public static readonly ILog Log = LogManager.GetLogger($"{nameof(AutoBusLines)}.{nameof(BusStopBikeLanePreserverState)}").SetShowsErrorsInUI(false);
        public static readonly List<HiddenSubObjectEntry> HiddenEntries = new List<HiddenSubObjectEntry>();

        public static void RestoreAll(EntityManager em)
        {
            if (HiddenEntries.Count == 0)
                return;

            for (int i = 0; i < HiddenEntries.Count; i++)
            {
                var entry = HiddenEntries[i];
                if (entry.Edge == Entity.Null || entry.SubObject == Entity.Null ||
                    !em.Exists(entry.Edge) || !em.Exists(entry.SubObject) ||
                    em.HasComponent<Deleted>(entry.Edge) || em.HasComponent<Deleted>(entry.SubObject) ||
                    !em.HasBuffer<Game.Objects.SubObject>(entry.Edge))
                {
                    continue;
                }

                var subObjects = em.GetBuffer<Game.Objects.SubObject>(entry.Edge);
                bool exists = false;
                for (int j = 0; j < subObjects.Length; j++)
                {
                    if (subObjects[j].m_SubObject == entry.SubObject)
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                    subObjects.Add(new Game.Objects.SubObject(entry.SubObject));
            }

            HiddenEntries.Clear();
        }
    }

    /// <summary>
    /// Runs in Modification3 after AttachSystem and strictly before CompositionSelectSystem.
    /// Temporarily hides attached BusStop SubObjects from road edges whose matching curb side
    /// carries a dedicated bicycle lane (CompositionFlags.Side.SecondaryLane), preventing
    /// vanilla NetSubSection rules (m_RequireNone = BusStop) from dropping the bike lane
    /// and merging it into the adjacent car lane.
    /// </summary>
    [UpdateAfter(typeof(Game.Objects.AttachSystem))]
    [UpdateBefore(typeof(Game.Net.CompositionSelectSystem))]
    public partial class BusStopBikeLanePreCompositionSystem : GameSystemBase
    {
        private EntityQuery _updatedNetQuery;
        private EntityQuery _updatedAttachedBusStopQuery;
        private CityConfigurationSystem _cityConfig;
        private readonly HashSet<Entity> _candidateEdges = new HashSet<Entity>();
        private readonly HashSet<Entity> _stopUpdatedEdges = new HashSet<Entity>();
        private int _totalPreservedLogs;

        protected override void OnCreate()
        {
            base.OnCreate();
            _cityConfig = World.GetOrCreateSystemManaged<CityConfigurationSystem>();

            _updatedNetQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Updated>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Game.Net.Node>(),
                    ComponentType.ReadOnly<Composition>(),
                    ComponentType.ReadOnly<Orphan>()
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>()
                }
            });

            _updatedAttachedBusStopQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Game.Routes.BusStop>(),
                    ComponentType.ReadOnly<Attached>(),
                    ComponentType.ReadOnly<Updated>()
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>()
                }
            });
        }

        protected override void OnDestroy()
        {
            BusStopBikeLanePreserverState.RestoreAll(EntityManager);
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            BusStopBikeLanePreserverState.RestoreAll(EntityManager);

            // Never run retroactively across loaded saves: preserves saved bus stop bays until a stop/road is edited.
            if (Mod.setting == null || !Mod.setting.PreserveBikeLanesAtBusStops)
                return;

            if (_updatedNetQuery.IsEmptyIgnoreFilter && _updatedAttachedBusStopQuery.IsEmptyIgnoreFilter)
                return;

            // Ensure AttachSystem's UpdateAttachedReferencesJob has flushed SubObject additions.
            CompleteDependency();
            _candidateEdges.Clear();
            _stopUpdatedEdges.Clear();

            using (var netEntities = _updatedNetQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < netEntities.Length; i++)
                {
                    Entity ent = netEntities[i];
                    if (EntityManager.HasComponent<Edge>(ent))
                        AddEdgeAndDirectNeighbors(ent, includeNeighbors: true);
                    else
                        CollectConnectedEdges(ent);
                }
            }

            using (var updatedAttached = _updatedAttachedBusStopQuery.ToComponentDataArray<Attached>(Allocator.Temp))
            {
                for (int i = 0; i < updatedAttached.Length; i++)
                {
                    Entity parentEdge = updatedAttached[i].m_Parent;
                    if (IsValidEdge(parentEdge))
                        _stopUpdatedEdges.Add(parentEdge);
                    AddEdgeAndDirectNeighbors(parentEdge, includeNeighbors: true);
                }
            }

            if (_candidateEdges.Count == 0)
                return;

            int hiddenCount = 0;
            foreach (var edge in _candidateEdges)
                hiddenCount += HideBikeLaneBusStopsOnEdge(edge);

            if (hiddenCount > 0 && _totalPreservedLogs < 20)
            {
                _totalPreservedLogs++;
                BusStopBikeLanePreserverState.Log.Info($"Preserved {hiddenCount} bicycle-lane curb side(s) during composition selection (candidates={_candidateEdges.Count}).");
            }
        }

        private bool IsValidEdge(Entity edge)
        {
            return edge != Entity.Null &&
                   EntityManager.Exists(edge) &&
                   !EntityManager.HasComponent<Deleted>(edge) &&
                   !EntityManager.HasComponent<Game.Tools.Temp>(edge) &&
                   EntityManager.HasComponent<Edge>(edge) &&
                   EntityManager.HasBuffer<Game.Objects.SubObject>(edge);
        }

        private void AddEdgeAndDirectNeighbors(Entity edge, bool includeNeighbors)
        {
            if (!IsValidEdge(edge))
                return;

            _candidateEdges.Add(edge);
            if (!includeNeighbors)
                return;

            var edgeComp = EntityManager.GetComponentData<Edge>(edge);
            CollectConnectedEdges(edgeComp.m_Start);
            CollectConnectedEdges(edgeComp.m_End);
        }

        private void CollectConnectedEdges(Entity node)
        {
            if (node == Entity.Null || !EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                return;

            var connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity adjEdge = connected[i].m_Edge;
                if (IsValidEdge(adjEdge))
                    _candidateEdges.Add(adjEdge);
            }
        }

        private int HideBikeLaneBusStopsOnEdge(Entity edge)
        {
            if (!EntityManager.HasComponent<Curve>(edge) || !EntityManager.HasComponent<PrefabRef>(edge))
                return 0;

            var subObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(edge);
            if (subObjects.Length == 0)
                return 0;

            if (!TryGetEdgeBikeLaneSides(edge, out bool hasLeftBike, out bool hasRightBike))
                return 0;

            // Preserve pre-existing PrimaryStop on unrelated neighbor updates unless a bus stop on this edge was itself updated.
            if (!_stopUpdatedEdges.Contains(edge) && EntityManager.HasComponent<Composition>(edge))
            {
                var comp = EntityManager.GetComponentData<Composition>(edge);
                if (comp.m_Edge != Entity.Null && EntityManager.HasComponent<NetCompositionData>(comp.m_Edge))
                {
                    var existingFlags = EntityManager.GetComponentData<NetCompositionData>(comp.m_Edge).m_Flags;
                    if ((existingFlags.m_Left & CompositionFlags.Side.PrimaryStop) != 0)
                        hasLeftBike = false;
                    if ((existingFlags.m_Right & CompositionFlags.Side.PrimaryStop) != 0)
                        hasRightBike = false;
                }
            }

            if (!hasLeftBike && !hasRightBike)
                return 0;

            var curve = EntityManager.GetComponentData<Curve>(edge);
            int hidden = 0;

            for (int i = subObjects.Length - 1; i >= 0; i--)
            {
                Entity subObject = subObjects[i].m_SubObject;
                if (!IsBusStopAffectingBikeLane(edge, curve, subObject, hasLeftBike, hasRightBike))
                    continue;

                BusStopBikeLanePreserverState.HiddenEntries.Add(new BusStopBikeLanePreserverState.HiddenSubObjectEntry
                {
                    Edge = edge,
                    SubObject = subObject
                });
                subObjects.RemoveAt(i);
                hidden++;
            }

            return hidden;
        }

        private bool IsBusStopAffectingBikeLane(Entity edge, in Curve curve, Entity subObject, bool hasLeftBike, bool hasRightBike)
        {
            if (subObject == Entity.Null || !EntityManager.Exists(subObject) ||
                EntityManager.HasComponent<Deleted>(subObject) ||
                EntityManager.HasComponent<Game.Tools.Temp>(subObject) ||
                !EntityManager.HasComponent<Game.Routes.BusStop>(subObject))
            {
                return false;
            }

            if (!TryGetSubObjectEdgeFlags(edge, in curve, subObject, out CompositionFlags objFlags))
                return false;

            bool hitsLeft = hasLeftBike && (objFlags.m_Left & CompositionFlags.Side.PrimaryStop) != 0;
            bool hitsRight = hasRightBike && (objFlags.m_Right & CompositionFlags.Side.PrimaryStop) != 0;
            return hitsLeft || hitsRight;
        }

        private bool TryGetEdgeBikeLaneSides(Entity edge, out bool hasLeftBike, out bool hasRightBike)
        {
            hasLeftBike = false;
            hasRightBike = false;

            var edgeComp = EntityManager.GetComponentData<Edge>(edge);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            if (!EntityManager.HasComponent<NetGeometryData>(prefab))
                return false;

            var geomData = EntityManager.GetComponentData<NetGeometryData>(prefab);
            var curve = EntityManager.GetComponentData<Curve>(edge);

            CompositionFlags upgradeFlags = EntityManager.HasComponent<Upgraded>(edge)
                ? EntityManager.GetComponentData<Upgraded>(edge).m_Flags
                : default;

            Game.Net.Elevation startElev = EntityManager.HasComponent<Game.Net.Elevation>(edgeComp.m_Start)
                ? EntityManager.GetComponentData<Game.Net.Elevation>(edgeComp.m_Start)
                : default;
            Game.Net.Elevation endElev = EntityManager.HasComponent<Game.Net.Elevation>(edgeComp.m_End)
                ? EntityManager.GetComponentData<Game.Net.Elevation>(edgeComp.m_End)
                : default;
            Game.Net.Elevation edgeElev = EntityManager.HasComponent<Game.Net.Elevation>(edge)
                ? EntityManager.GetComponentData<Game.Net.Elevation>(edge)
                : default;
            CompositionFlags elevationFlags = NetCompositionHelpers.GetElevationFlags(startElev, edgeElev, endElev, geomData);

            if (EntityManager.HasComponent<Fixed>(edge) && EntityManager.HasBuffer<FixedNetElement>(prefab))
            {
                int fixedIdx = EntityManager.GetComponentData<Fixed>(edge).m_Index;
                var fixedElems = EntityManager.GetBuffer<FixedNetElement>(prefab, true);
                if (fixedIdx >= 0 && fixedIdx < fixedElems.Length)
                {
                    upgradeFlags |= fixedElems[fixedIdx].m_SetState;
                    elevationFlags &= ~fixedElems[fixedIdx].m_UnsetState;
                }
            }

            CompositionFlags subObjFlags = default;
            var subObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(edge, true);
            for (int i = 0; i < subObjects.Length; i++)
            {
                Entity subObj = subObjects[i].m_SubObject;
                if (subObj == Entity.Null || !EntityManager.Exists(subObj) ||
                    EntityManager.HasComponent<Deleted>(subObj) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(subObj) ||
                    EntityManager.HasComponent<Game.Routes.BusStop>(subObj))
                    continue;
                if (TryGetSubObjectEdgeFlags(edge, in curve, subObj, out CompositionFlags flags))
                    subObjFlags |= flags;
            }

            CompositionFlags baseFlags = upgradeFlags | subObjFlags | elevationFlags;
            baseFlags.m_General |= CompositionFlags.General.Edge;

            bool isLht = _cityConfig != null && _cityConfig.leftHandTraffic;
            if ((geomData.m_Flags & Game.Net.GeometryFlags.IsLefthanded) != 0 != isLht)
            {
                if ((geomData.m_Flags & Game.Net.GeometryFlags.InvertCompositionHandedness) != 0)
                    baseFlags.m_General |= CompositionFlags.General.Invert;
                if ((geomData.m_Flags & Game.Net.GeometryFlags.FlipCompositionHandedness) != 0)
                    baseFlags.m_General |= CompositionFlags.General.Flip;
            }

            CompositionFlags stateFlags = baseFlags;
            if (EntityManager.HasBuffer<NetGeometryEdgeState>(prefab))
            {
                var edgeStates = EntityManager.GetBuffer<NetGeometryEdgeState>(prefab, true);
                for (int i = 0; i < edgeStates.Length; i++)
                {
                    var st = edgeStates[i];
                    if (NetCompositionHelpers.TestEdgeFlags(st, baseFlags))
                        stateFlags |= st.m_State;
                }
            }

            hasLeftBike = (stateFlags.m_Left & CompositionFlags.Side.SecondaryLane) != 0;
            hasRightBike = (stateFlags.m_Right & CompositionFlags.Side.SecondaryLane) != 0;
            return hasLeftBike || hasRightBike;
        }

        private bool TryGetSubObjectEdgeFlags(Entity edge, in Curve curve, Entity subObject, out CompositionFlags flags)
        {
            flags = default;
            if (subObject == Entity.Null || !EntityManager.Exists(subObject) ||
                EntityManager.HasComponent<Deleted>(subObject) ||
                EntityManager.HasComponent<Game.Tools.Temp>(subObject) ||
                !EntityManager.HasComponent<PrefabRef>(subObject))
                return false;

            Entity subPrefab = EntityManager.GetComponentData<PrefabRef>(subObject).m_Prefab;
            if (!EntityManager.HasComponent<NetObjectData>(subPrefab) || !EntityManager.HasComponent<PlaceableObjectData>(subPrefab))
                return false;

            var netObjData = EntityManager.GetComponentData<NetObjectData>(subPrefab);
            var placeableData = EntityManager.GetComponentData<PlaceableObjectData>(subPrefab);

            flags = netObjData.m_CompositionFlags & ~CompositionFlags.nodeMask;
            if ((placeableData.m_Flags & Game.Objects.PlacementFlags.Attached) != 0 &&
                EntityManager.HasComponent<Attached>(subObject) &&
                EntityManager.HasComponent<Game.Objects.Transform>(subObject))
            {
                var attached = EntityManager.GetComponentData<Attached>(subObject);
                if (attached.m_Parent != edge)
                {
                    flags = default;
                    return false;
                }

                var transform = EntityManager.GetComponentData<Game.Objects.Transform>(subObject);
                float3 curvePos = MathUtils.Position(curve.m_Bezier, attached.m_CurvePosition);
                float2 curveLeftXZ = MathUtils.Left(math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, attached.m_CurvePosition)).xz);
                float sideDot = math.dot(curveLeftXZ, transform.m_Position.xz - curvePos.xz);
                if (sideDot > 0f)
                {
                    flags = NetCompositionHelpers.InvertCompositionFlags(flags);
                }
            }

            return (flags.m_Left != 0 || flags.m_Right != 0);
        }
    }

    /// <summary>
    /// Runs in Modification3 strictly after CompositionSelectSystem and before ModificationBarrier3.
    /// Restores any BusStop SubObjects temporarily hidden during CompositionSelectSystem so that
    /// AttachPositionSystem, SubObject lifecycle, bulldozing, and serialization remain untouched.
    /// </summary>
    [UpdateAfter(typeof(Game.Net.CompositionSelectSystem))]
    [UpdateBefore(typeof(ModificationBarrier3))]
    public partial class BusStopBikeLanePostCompositionSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            if (BusStopBikeLanePreserverState.HiddenEntries.Count == 0)
                return;

            // Ensure CompositionSelectSystem's SelectCompositionJob has finished reading SubObject buffers.
            CompleteDependency();
            BusStopBikeLanePreserverState.RestoreAll(EntityManager);
        }
    }
}
