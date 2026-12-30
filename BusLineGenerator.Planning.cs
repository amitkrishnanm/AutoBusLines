// AutoBusLines v0.2.0 - Tour planning layer
//
// Everything in here is pure planning: it decides WHICH stops go on WHICH line and in what
// ORDER. The game's own RoutePathSystem then pathfinds between consecutive stops, so the
// quality of these tours is what decides whether buses drive sensible routes.
//
// Changes vs. the old inline "Step 3" in OnUpdate (v0.1.x):
//   * Stop direction is derived from which side of the road the stop sits on (or the road's
//     one-way flow), NOT from the stop's rotation. Vanilla roadside objects face the road
//     (perpendicular to traffic), so rotation said nothing about travel direction.
//   * FindShortestRoadPath is a proper edge-state search, so the "no hairpin U-turn" rule can
//     no longer hide valid paths, and dead ends (where the game does allow a U-turn) work.
//   * Every candidate loop goes through ValidateCycle: legal one-way direction, contiguous,
//     no illegal hairpin, and <= maxRouteLength.
//   * Phase A orients the second corridor against the first (it always assumed "reversed").
//   * Phase B plans a real turnaround at corridor ends instead of an implicit U-turn.
//   * Phases D/F insert stops where they cost the least detour instead of "after the nearest stop".
//   * Phase C looks at candidates nearest-first and stops early (was O(N^2) path searches).
//   * Diagnostics: a per-run summary plus a warning for every tour with an unreachable leg.

using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;
using Edge = Game.Net.Edge;

namespace AutoBusLines
{
    public partial class BusLineGenerator
    {
        private const float HAIRPIN_COS = -0.80f;   // turning sharper than ~143 degrees counts as a U-turn

        // Node -> number of distinct road edges touching it (filled by BuildDirectedRoadGraph).
        private Dictionary<Entity, int> _nodeDegree = new Dictionary<Entity, int>();

        // Node -> legal (fromEdge, toEdge) transitions from live SubLanes (for nodes with CarLane SubLanes).
        private Dictionary<Entity, HashSet<(Entity, Entity)>> _legalNodeTurns = new Dictionary<Entity, HashSet<(Entity, Entity)>>();
        private HashSet<Entity> _nodesWithCarSubLanes = new HashSet<Entity>();
        private int _zeroTurnNodesCount = 0;
        private int _deg2ZeroArcBypassedCount = 0;
        private int _deg2ZeroLegalBypassedCount = 0;
        private readonly List<string> _zeroTurnNodeSamples = new List<string>();
        private readonly List<string> _deg2BypassSamples = new List<string>();

        private struct SearchState
        {
            public DirectedRoadEdge Edge;
            public float G;
            public int Prev;
            public bool Closed;
        }

        private const float MAX_AVG_STOP_SPACING = 1500f;   // a trunk line must average at least one stop per this many metres of loop
        private const float FEEDER_CLOSING_LIMIT = 4000f;   // longest stop-less drive allowed to close a feeder loop
        private const int LASTMILE_CANDIDATES = 8;        // insertion points re-checked against the real road graph
        private const float LASTMILE_MAX_DETOUR = 2500f;  // never wedge a stop in if it costs the line more than this

        private struct InsertionCandidate
        {
            public int Tour;
            public int Pos;
            public float Cost;
        }

        private struct StopCandidate
        {
            public float Bound;
            public int Index;
        }

        private class PlanContext
        {
            public Dictionary<Entity, List<DirectedRoadEdge>> NodeOutEdges;
            public Dictionary<Entity, float3> NodePositions;
            public Dictionary<Entity, List<PlacedStop>> EdgeForwardStops;
            public Dictionary<Entity, List<PlacedStop>> EdgeBackwardStops;
            public List<PlacedStop> Stops;
            public List<RoadCorridor> Corridors;
            public List<List<PlacedStop>> Tours = new List<List<PlacedStop>>();
            public HashSet<Entity> Served = new HashSet<Entity>();
            public Dictionary<Entity, int> StopUseCount = new Dictionary<Entity, int>();
            public HashSet<Entity> FailedSeeds = new HashSet<Entity>();
            public HashSet<int> UsedCorridors = new HashSet<int>();
            public HashSet<Entity> ReservedPlatformBays = new HashSet<Entity>();
            public HashSet<List<PlacedStop>> HubConnectorTours = new HashSet<List<PlacedStop>>();
            public int MinStops;
            public int MaxStops;
            public float MaxRouteLength;
            public Entity DistrictFilter = Entity.Null;

            // Per-stop caches, indexed like Stops
            public Dictionary<Entity, int> StopIndex = new Dictionary<Entity, int>();
            public bool[] HasEdge;
            public bool[] ServesForward;
            public float[] AlongTravel;       // 0..1 position along the stop's travel direction on its edge
            public DirectedRoadEdge[] StopEdge;
            public float3[] StopFromPos;
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private bool IsDeadEndNode(Entity node)
        {
            return _nodeDegree.TryGetValue(node, out int d) && d <= 1;
        }

        private static bool IsHairpin(float3 headingIn, float3 headingOut)
        {
            if (math.lengthsq(headingIn) < 0.001f || math.lengthsq(headingOut) < 0.001f)
                return false;
            return math.dot(headingIn, headingOut) < HAIRPIN_COS;
        }

        private bool IsLegalNodeTurn(Entity node, Entity fromEdge, Entity toEdge)
        {
            if (fromEdge == Entity.Null || toEdge == Entity.Null)
                return true;
            if (!_nodesWithCarSubLanes.Contains(node))
                return true;
            return _legalNodeTurns.TryGetValue(node, out var turns) && turns.Contains((fromEdge, toEdge));
        }

        // A bus may turn from (fromEdge, headingIn) to (toEdge, headingOut) at this node unless
        // it is an illegal hairpin U-turn or disallowed by live node SubLane turn connectivity.
        // Dead ends are the exception: the game turns vehicles around there.
        private bool CanTurn(Entity node, Entity fromEdge, float3 headingIn, Entity toEdge, float3 headingOut)
        {
            if (IsDeadEndNode(node))
                return true;
            if (IsHairpin(headingIn, headingOut))
                return false;
            return IsLegalNodeTurn(node, fromEdge, toEdge);
        }

        private bool IsLeftHandTraffic()
        {
            var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
            return cityConfig != null && cityConfig.leftHandTraffic;
        }

        // True if the stop serves traffic travelling edge.m_Start -> edge.m_End.
        // Uses the closest CarLane (matching WaypointConnectionSystem.FindLane), the stop's position,
        // and the road's flow on one-way roads. Handles asymmetric roads and medians precisely.
        private bool StopServesEdgeForward(PlacedStop stop)
        {
            var roadEnt = stop.RoadEntity;
            if (roadEnt != Entity.Null && EntityManager.Exists(roadEnt) && EntityManager.HasComponent<Curve>(roadEnt))
            {
                var curve = EntityManager.GetComponentData<Curve>(roadEnt);

                if (IsOneWayRoad(roadEnt, out bool flowForward))
                    return flowForward;

                // 1. Check actual CarLanes on roadEnt to find the closest lane to stop.Position.
                // This matches WaypointConnectionSystem.FindLane with 100% precision, handling
                // asymmetric roads (e.g. 2 lanes one way, 1 lane other way), bus lanes, medians, and offsets.
                if (EntityManager.HasBuffer<Game.Net.SubLane>(roadEnt))
                {
                    var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(roadEnt);
                    Entity bestLane = Entity.Null;
                    float bestDistSq = float.MaxValue;
                    bool bestIsInvert = false;

                    bool hasStopForward = math.lengthsq(stop.Forward.xz) > 0.001f;

                    // Pass 0-1: non-SlaveLane (Master/primary) matching stopForward then any direction
                    // Pass 2-3: fallback to SlaveLane if an edge has no non-SlaveLane car sublanes
                    for (int slavePhase = 0; slavePhase < 2 && bestLane == Entity.Null; slavePhase++)
                    {
                        bool allowSlave = slavePhase == 1;
                        for (int pass = hasStopForward ? 0 : 1; pass < 2; pass++)
                        {
                            for (int l = 0; l < subLanes.Length; l++)
                            {
                                Entity subLane = subLanes[l].m_SubLane;
                                bool isSlave = EntityManager.HasComponent<Game.Net.SlaveLane>(subLane);
                                if (!EntityManager.HasComponent<Game.Net.CarLane>(subLane) ||
                                    !EntityManager.HasComponent<Curve>(subLane) ||
                                    (!allowSlave && isSlave))
                                    continue;

                                var carLane = EntityManager.GetComponentData<Game.Net.CarLane>(subLane);
                                if ((carLane.m_Flags & (Game.Net.CarLaneFlags.SideConnection | Game.Net.CarLaneFlags.Forbidden)) != 0)
                                    continue;

                                if (EntityManager.HasComponent<PrefabRef>(subLane))
                                {
                                    Entity lanePrefab = EntityManager.GetComponentData<PrefabRef>(subLane).m_Prefab;
                                    if (EntityManager.HasComponent<CarLaneData>(lanePrefab))
                                    {
                                        var laneData = EntityManager.GetComponentData<CarLaneData>(lanePrefab);
                                        if ((laneData.m_RoadTypes & Game.Net.RoadTypes.Car) == 0)
                                            continue; // Skip bicycle tracks, pedestrian lanes, etc.
                                        if ((int)laneData.m_MaxSize < (int)SizeClass.Large)
                                            continue;
                                    }
                                }

                                var laneCurve = EntityManager.GetComponentData<Curve>(subLane);
                                float dist = MathUtils.Distance(laneCurve.m_Bezier.xz, stop.Position.xz, out float t);

                                if (pass == 0 && hasStopForward)
                                {
                                    float3 laneDir = math.normalizesafe(MathUtils.Tangent(laneCurve.m_Bezier, t));
                                    if (math.dot(laneDir.xz, stop.Forward.xz) < 0.2f)
                                        continue;
                                }

                                float dSq = dist * dist;
                                if (dSq < bestDistSq)
                                {
                                    bestDistSq = dSq;
                                    bestLane = subLane;
                                    bestIsInvert = (carLane.m_Flags & Game.Net.CarLaneFlags.Invert) != 0;
                                }
                            }

                            if (bestLane != Entity.Null)
                                break;
                        }
                    }

                    if (bestLane != Entity.Null)
                    {
                        // Invert flag means the lane flows in reverse direction (end -> start).
                        // Absence of Invert flag means it flows in forward direction (start -> end).
                        return !bestIsInvert;
                    }
                }

                // Fallback to geometric check if sublanes are not yet allocated
                float3 roadTan = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, stop.RoadT), new float3(0, 0, 1));
                return math.dot(stop.Forward.xz, roadTan.xz) >= 0f;
            }
            return true;
        }

        private bool TryGetStopDirectedEdge(PlacedStop stop, bool servesForward, out DirectedRoadEdge dEdge)
        {
            dEdge = default(DirectedRoadEdge);
            var roadEnt = stop.RoadEntity;
            if (roadEnt == Entity.Null || !EntityManager.HasComponent<Edge>(roadEnt) || !EntityManager.HasComponent<Curve>(roadEnt))
                return false;

            var edge = EntityManager.GetComponentData<Edge>(roadEnt);
            var curve = EntityManager.GetComponentData<Curve>(roadEnt);
            if (edge.m_Start == Entity.Null || edge.m_End == Entity.Null)
                return false;

            float3 tan0 = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 0f), new float3(0, 0, 1));
            float3 tan1 = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 1f), new float3(0, 0, 1));

            dEdge = new DirectedRoadEdge
            {
                EdgeEntity = roadEnt,
                FromNode = servesForward ? edge.m_Start : edge.m_End,
                ToNode = servesForward ? edge.m_End : edge.m_Start,
                Length = MathUtils.Length(curve.m_Bezier),
                TangentAtFrom = servesForward ? tan0 : -tan1,
                TangentAtTo = servesForward ? tan1 : -tan0
            };
            return true;
        }

        private static float PathLength(List<DirectedRoadEdge> path)
        {
            float len = 0f;
            for (int i = 0; i < path.Count; i++)
                len += path[i].Length;
            return len;
        }

        // ------------------------------------------------------------------
        // Path search (edge-state A*) and cycle validation
        // ------------------------------------------------------------------

        private class IntMinHeap
        {
            private struct Item { public int Id; public float Priority; }
            private readonly List<Item> _items = new List<Item>();
            public int Count { get { return _items.Count; } }

            public void Enqueue(int id, float priority)
            {
                _items.Add(new Item { Id = id, Priority = priority });
                int c = _items.Count - 1;
                while (c > 0)
                {
                    int p = (c - 1) / 2;
                    if (_items[c].Priority >= _items[p].Priority) break;
                    var tmp = _items[c]; _items[c] = _items[p]; _items[p] = tmp;
                    c = p;
                }
            }

            public int Dequeue()
            {
                int result = _items[0].Id;
                int last = _items.Count - 1;
                _items[0] = _items[last];
                _items.RemoveAt(last);
                int p = 0;
                while (true)
                {
                    int l = 2 * p + 1, r = 2 * p + 2, s = p;
                    if (l < _items.Count && _items[l].Priority < _items[s].Priority) s = l;
                    if (r < _items.Count && _items[r].Priority < _items[s].Priority) s = r;
                    if (s == p) break;
                    var tmp = _items[p]; _items[p] = _items[s]; _items[s] = tmp;
                    p = s;
                }
                return result;
            }
        }

        private static long EdgeStateKey(DirectedRoadEdge e)
        {
            return ((long)e.EdgeEntity.Index << 32) ^ (uint)e.FromNode.Index;
        }

        /// <summary>
        /// Shortest legal drive from startNode (arriving with initialHeading) to endNode.
        /// The search state is the directed edge, so turn restrictions are exact.
        /// - startNode == endNode returns an empty path when no turnaround is needed; if the
        ///   required exitHeading would be a hairpin there, it searches for a real loop instead.
        /// - exitHeading (optional): the heading of the edge that will be taken after arriving.
        /// Returns null when no legal path exists within maxSearchDistance.
        /// </summary>
        private List<DirectedRoadEdge> FindShortestRoadPath(
            Entity startNode,
            Entity endNode,
            float3 initialHeading,
            Dictionary<Entity, List<DirectedRoadEdge>> nodeOutEdges,
            Dictionary<Entity, float3> nodePositions,
            float maxSearchDistance = 2000.0f,
            bool requireNonEmpty = false,
            float3 exitHeading = default(float3),
            Entity initialFromEdge = default(Entity),
            Entity finalToEdge = default(Entity))
        {
            if (startNode == Entity.Null || endNode == Entity.Null)
                return null;

            bool hasExit = math.lengthsq(exitHeading) > 0.001f;

            if (startNode == endNode && !requireNonEmpty)
            {
                if (!hasExit || CanTurn(startNode, initialFromEdge, initialHeading, finalToEdge, exitHeading))
                    return new List<DirectedRoadEdge>();
                // otherwise fall through: we need an actual loop back to this node
            }

            List<DirectedRoadEdge> startEdges;
            if (!nodeOutEdges.TryGetValue(startNode, out startEdges))
                return null;

            float3 targetPos;
            if (!nodePositions.TryGetValue(endNode, out targetPos))
                targetPos = float3.zero;

            var states = new List<SearchState>();
            var index = new Dictionary<long, int>();
            var heap = new IntMinHeap();

            void Relax(DirectedRoadEdge edge, float g, int prev)
            {
                long key = EdgeStateKey(edge);
                float h = 0f;
                float3 np;
                if (nodePositions.TryGetValue(edge.ToNode, out np))
                    h = math.distance(np, targetPos);

                int id;
                if (index.TryGetValue(key, out id))
                {
                    var existing = states[id];
                    if (existing.Closed || g >= existing.G)
                        return;
                    existing.G = g;
                    existing.Prev = prev;
                    states[id] = existing;
                }
                else
                {
                    id = states.Count;
                    index[key] = id;
                    states.Add(new SearchState { Edge = edge, G = g, Prev = prev, Closed = false });
                }
                heap.Enqueue(id, g + h);
            }

            for (int i = 0; i < startEdges.Count; i++)
            {
                var e = startEdges[i];
                if (!CanTurn(startNode, initialFromEdge, initialHeading, e.EdgeEntity, e.TangentAtFrom))
                    continue;
                Relax(e, e.Length, -1);
            }

            int goal = -1;
            while (heap.Count > 0)
            {
                int id = heap.Dequeue();
                var st = states[id];
                if (st.Closed)
                    continue;
                st.Closed = true;
                states[id] = st;

                var cur = st.Edge;
                if (cur.ToNode == endNode && (!hasExit || CanTurn(endNode, cur.EdgeEntity, cur.TangentAtTo, finalToEdge, exitHeading)))
                {
                    goal = id;
                    break;
                }

                if (st.G > maxSearchDistance)
                    continue;

                List<DirectedRoadEdge> outs;
                if (!nodeOutEdges.TryGetValue(cur.ToNode, out outs))
                    continue;

                for (int i = 0; i < outs.Count; i++)
                {
                    var next = outs[i];
                    // Never allow mid-route cul-de-sac / dead-end U-turns as a shortcut during path search.
                    if (next.EdgeEntity == cur.EdgeEntity && IsHairpin(cur.TangentAtTo, next.TangentAtFrom))
                        continue;
                    if (!CanTurn(cur.ToNode, cur.EdgeEntity, cur.TangentAtTo, next.EdgeEntity, next.TangentAtFrom))
                        continue;
                    Relax(next, st.G + next.Length, id);
                }
            }

            if (goal < 0)
                return null;

            var path = new List<DirectedRoadEdge>();
            for (int s = goal; s >= 0; s = states[s].Prev)
                path.Add(states[s].Edge);
            path.Reverse();
            return path;
        }

        private static bool IsLegalDirectedEdge(DirectedRoadEdge e, Dictionary<Entity, List<DirectedRoadEdge>> nodeOutEdges)
        {
            List<DirectedRoadEdge> outs;
            if (!nodeOutEdges.TryGetValue(e.FromNode, out outs))
                return false;
            for (int i = 0; i < outs.Count; i++)
            {
                if (outs[i].EdgeEntity == e.EdgeEntity && outs[i].ToNode == e.ToNode)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A cycle is only usable if every edge is driven in a legal direction, the edges join up
        /// (and close), no joint is an illegal hairpin, and the loop respects the length cap.
        /// </summary>
        private bool ValidateCycle(List<DirectedRoadEdge> cycle, Dictionary<Entity, List<DirectedRoadEdge>> nodeOutEdges, out float totalLength, float maxRouteLength)
        {
            totalLength = 0f;
            int n = cycle.Count;
            if (n == 0)
                return false;

            for (int i = 0; i < n; i++)
            {
                var e = cycle[i];
                totalLength += e.Length;
                if (!IsLegalDirectedEdge(e, nodeOutEdges))
                    return false;

                var next = cycle[(i + 1) % n];
                if (e.ToNode != next.FromNode)
                    return false;
                if (!CanTurn(e.ToNode, e.EdgeEntity, e.TangentAtTo, next.EdgeEntity, next.TangentAtFrom))
                    return false;
            }
            return totalLength <= maxRouteLength;
        }

        private static List<DirectedRoadEdge> Concat(params List<DirectedRoadEdge>[] parts)
        {
            var all = new List<DirectedRoadEdge>();
            for (int i = 0; i < parts.Length; i++)
                all.AddRange(parts[i]);
            return all;
        }

        // ------------------------------------------------------------------
        // Planning entry point
        // ------------------------------------------------------------------

        private List<List<PlacedStop>> PlanTours(
            List<PlacedStop> allGlobalStops,
            List<RoadCorridor> allCorridors,
            int minStopsPerLine,
            int maxStopsPerLine,
            float maxRouteLength,
            HashSet<Entity> alreadyCoveredStops,
            Entity districtFilter,
            out HashSet<Entity> servedStopEntities)
        {
            var ctx = PreparePlanContextAndHubs(
                allGlobalStops, allCorridors, minStopsPerLine, maxStopsPerLine, maxRouteLength,
                alreadyCoveredStops, districtFilter);
            PlanCorridorsPhase(ctx);
            PlanLocalAndValidatePhase(ctx);

            servedStopEntities = ctx.Served;
            return ctx.Tours;
        }

        private PlanContext PreparePlanContextAndHubs(
            List<PlacedStop> allGlobalStops,
            List<RoadCorridor> allCorridors,
            int minStopsPerLine,
            int maxStopsPerLine,
            float maxRouteLength,
            HashSet<Entity> alreadyCoveredStops,
            Entity districtFilter)
        {
            List<RoadCorridor> corridors = allCorridors;
            if (districtFilter != Entity.Null)
            {
                var districtCorridors = new List<RoadCorridor>();
                for (int c = 0; c < allCorridors.Count; c++)
                {
                    var corr = allCorridors[c];
                    bool inDistrict = false;
                    for (int s = 0; s < corr.Segments.Count; s++)
                    {
                        if (IsRoadInDistrict(corr.Segments[s].RoadEntity, districtFilter))
                        {
                            inDistrict = true;
                            break;
                        }
                    }
                    if (inDistrict)
                    {
                        districtCorridors.Add(corr);
                    }
                }
                corridors = districtCorridors;
                log.Info($"PlanTours: Scoped corridors to {corridors.Count} of {allCorridors.Count} for target district.");
            }

            var ctx = new PlanContext
            {
                Stops = allGlobalStops,
                Corridors = corridors,
                MinStops = minStopsPerLine,
                MaxStops = maxStopsPerLine,
                MaxRouteLength = maxRouteLength,
                DistrictFilter = districtFilter
            };

            // Pre-seed ctx.Served with already covered curbside stops
            if (alreadyCoveredStops != null)
            {
                for (int i = 0; i < allGlobalStops.Count; i++)
                {
                    var st = allGlobalStops[i];
                    if (!st.IsStationBay && alreadyCoveredStops.Contains(st.StopEntity))
                    {
                        ctx.Served.Add(st.StopEntity);
                    }
                }
            }

            BuildDirectedRoadGraph(out ctx.NodeOutEdges, out ctx.NodePositions);
            IndexStopsByDirectedEdge(allGlobalStops, out ctx.EdgeForwardStops, out ctx.EdgeBackwardStops);
            PrecomputeStopInfo(ctx);
            LogPlanGraphDiagnostics(ctx);
            if (Mod.setting != null && Mod.setting.ConnectTransitHubs)
            {
                PlanHubConnectorLines(ctx);
            }
            PlanStationHubLoops(ctx);
            return ctx;
        }

        private static float GetValidationLegSearchLimit(PlanContext ctx)
        {
            return math.clamp(ctx.MaxRouteLength * 0.8f, 6000f, 20000f);
        }

        private static int CountUnservedCurbsideStops(PlanContext ctx)
        {
            int count = 0;
            for (int i = 0; i < ctx.Stops.Count; i++)
            {
                if (!ctx.Stops[i].IsStationBay && ctx.HasEdge[i] && !ctx.Served.Contains(ctx.Stops[i].StopEntity))
                    count++;
            }
            return count;
        }

        private void PlanCorridorsPhase(PlanContext ctx)
        {
            PlanTrunkCouplets(ctx, ctx.MinStops);
            PlanSingleCorridorLoops(ctx, ctx.MinStops);
        }

        private void PlanLocalAndValidatePhase(PlanContext ctx)
        {
            PlanFeederLoops(ctx, ctx.MinStops);
            AbsorbUnservedStopsIntoExistingTours(ctx);
            PlanResidualLoops(ctx, ctx.MinStops);
            PlanUnservedClusters(ctx, ctx.MinStops);
            AbsorbUnservedStopsIntoExistingTours(ctx);

            int halfMinStops = math.max(ABSOLUTE_MIN_STOPS, math.min(ctx.MinStops, math.max(6, ctx.MinStops / 2)));
            int remainingAfterStrict = CountUnservedCurbsideStops(ctx);
            if (remainingAfterStrict >= ABSOLUTE_MIN_STOPS && halfMinStops < ctx.MinStops)
            {
                log.Info($"PlanLocalAndValidatePhase: {remainingAfterStrict} unserved stop(s) could not join existing lines after MinStops={ctx.MinStops}; trying minStops={halfMinStops}.");
                ctx.FailedSeeds.Clear();
                PlanStationHubLoops(ctx, halfMinStops);
                PlanTrunkCouplets(ctx, halfMinStops);
                PlanSingleCorridorLoops(ctx, halfMinStops);
                PlanFeederLoops(ctx, halfMinStops);
                AbsorbUnservedStopsIntoExistingTours(ctx);
                PlanResidualLoops(ctx, halfMinStops);
                PlanUnservedClusters(ctx, halfMinStops);
                AbsorbUnservedStopsIntoExistingTours(ctx);
            }

            int relaxedMinStops = math.max(ABSOLUTE_MIN_STOPS, math.min(ctx.MinStops, 6));
            int remainingAfterHalf = CountUnservedCurbsideStops(ctx);
            if (remainingAfterHalf >= ABSOLUTE_MIN_STOPS && relaxedMinStops < halfMinStops)
            {
                log.Info($"PlanLocalAndValidatePhase: {remainingAfterHalf} unserved stop(s) remain after minStops={halfMinStops}; running relaxed coverage pass with minStops={relaxedMinStops}.");
                ctx.FailedSeeds.Clear();
                PlanTrunkCouplets(ctx, relaxedMinStops);
                PlanSingleCorridorLoops(ctx, relaxedMinStops);
                PlanFeederLoops(ctx, relaxedMinStops);
                AbsorbUnservedStopsIntoExistingTours(ctx);
                PlanResidualLoops(ctx, relaxedMinStops);
                PlanUnservedClusters(ctx, relaxedMinStops);
                AbsorbUnservedStopsIntoExistingTours(ctx);
            }

            // Build fallback legal loops before consolidating small tours so any undersized fallback loops
            // are also merged into nearby existing/main lines whenever reachable.
            RunFallbackLegalLoops(ctx);
            ValidateAndPruneTours(ctx);
            ConsolidateSmallTours(ctx, ctx.MinStops);
            AbsorbUnservedStopsIntoExistingTours(ctx);
            ValidateAndPruneTours(ctx);

            // Re-cover any leftover unserved neighborhood pockets orphaned by consolidation or oversized-tour trimming
            int remainingAfterConsolidate = CountUnservedCurbsideStops(ctx);
            if (remainingAfterConsolidate >= relaxedMinStops)
            {
                log.Info($"PlanLocalAndValidatePhase: {remainingAfterConsolidate} unserved stop(s) remain after consolidation; running recovery pass with minStops={relaxedMinStops}.");
                ctx.FailedSeeds.Clear();
                PlanFeederLoops(ctx, relaxedMinStops);
                PlanUnservedClusters(ctx, relaxedMinStops);
                AbsorbUnservedStopsIntoExistingTours(ctx);
                ValidateAndPruneTours(ctx);
            }

            DiagnoseTours(ctx);
        }

        private void RunFallbackLegalLoops(PlanContext ctx)
        {
            var remainingUnserved = new List<PlacedStop>();
            for (int i = 0; i < ctx.Stops.Count; i++)
            {
                if (!ctx.Stops[i].IsStationBay && !ctx.Served.Contains(ctx.Stops[i].StopEntity) && ctx.HasEdge[i])
                    remainingUnserved.Add(ctx.Stops[i]);
            }

            if (remainingUnserved.Count < ABSOLUTE_MIN_STOPS)
                return;

            var fallbackClusters = ClusterStopsByDistance(remainingUnserved, 2500f);
            for (int c = 0; c < fallbackClusters.Count; c++)
            {
                var clusterStops = fallbackClusters[c];
                if (clusterStops.Count < ABSOLUTE_MIN_STOPS)
                    continue;

                BuildFallbackLegalLoops(ctx, clusterStops);
            }
        }

        private void LogPlanGraphDiagnostics(PlanContext ctx)
        {
            int graphNodes = ctx.NodePositions != null ? ctx.NodePositions.Count : 0;
            int directedEdges = 0;
            var nodesWithOut = 0;
            if (ctx.NodeOutEdges != null)
            {
                foreach (var kv in ctx.NodeOutEdges)
                {
                    if (kv.Value != null && kv.Value.Count > 0)
                    {
                        nodesWithOut++;
                        directedEdges += kv.Value.Count;
                    }
                }
            }

            int totalStops = ctx.Stops != null ? ctx.Stops.Count : 0;
            int stopsWithEdge = 0;
            int stopsDeadOut = 0;
            int stopsNoTurnOut = 0;
            int stopsFwd = 0;
            int stopsRev = 0;
            var deadStopSamples = new List<string>();

            for (int i = 0; i < totalStops; i++)
            {
                if (!ctx.HasEdge[i])
                    continue;
                stopsWithEdge++;
                if (ctx.ServesForward[i]) stopsFwd++; else stopsRev++;

                var de = ctx.StopEdge[i];
                List<DirectedRoadEdge> outs = null;
                bool hasOut = ctx.NodeOutEdges != null && ctx.NodeOutEdges.TryGetValue(de.ToNode, out outs) && outs.Count > 0;
                if (!hasOut)
                {
                    stopsDeadOut++;
                    continue;
                }

                bool hasLegalNext = false;
                for (int o = 0; o < outs.Count; o++)
                {
                    if (CanTurn(de.ToNode, de.EdgeEntity, de.TangentAtTo, outs[o].EdgeEntity, outs[o].TangentAtFrom))
                    {
                        hasLegalNext = true;
                        break;
                    }
                }

                if (!hasLegalNext)
                {
                    stopsNoTurnOut++;
                    if (deadStopSamples.Count < 5)
                    {
                        bool inCarSub = _nodesWithCarSubLanes.Contains(de.ToNode);
                        int legalCnt = _legalNodeTurns.TryGetValue(de.ToNode, out var lt) ? lt.Count : -1;
                        int deg = _nodeDegree.TryGetValue(de.ToNode, out int d) ? d : -1;
                        deadStopSamples.Add($"stop={ctx.Stops[i].StopEntity.Index}(road={de.EdgeEntity.Index},toNode={de.ToNode.Index},deg={deg},outs={outs.Count},inCarSub={inCarSub},legalTurns={legalCnt})");
                    }
                }
            }

            log.Info($"Graph Diagnostics: nodes={graphNodes} (withOut={nodesWithOut}, carSubLaneNodes={_nodesWithCarSubLanes.Count}, zeroTurnMultiEdgeNodes={_zeroTurnNodesCount}, deg2ZeroArcBypassed={_deg2ZeroArcBypassedCount}, deg2ZeroLegalBypassed={_deg2ZeroLegalBypassedCount}), directedEdges={directedEdges}; stopsWithEdge={stopsWithEdge}/{totalStops} (fwd={stopsFwd}, rev={stopsRev}, noOutEdges={stopsDeadOut}, noLegalNextTurn={stopsNoTurnOut}).");
            if (_deg2BypassSamples.Count > 0)
                log.Info($"Graph Diagnostics Deg2 Bypass (sample): {string.Join("; ", _deg2BypassSamples)}");
            if (_zeroTurnNodeSamples.Count > 0)
                log.Warn($"Graph Diagnostics Zero-Turn Nodes (sample): {string.Join("; ", _zeroTurnNodeSamples)}");
            if (deadStopSamples.Count > 0)
                log.Warn($"Graph Diagnostics Stops Stuck at Exit (sample): {string.Join("; ", deadStopSamples)}");
        }

        private void BuildFallbackLegalLoops(PlanContext ctx, List<PlacedStop> clusterStops)
        {
            const int MAX_FALLBACK_EXPAND_PROBES = 12;
            const int MAX_FALLBACK_SEEDS = 250;
            const float FALLBACK_EXPAND_RADIUS = 3500f;

            float legLimit = GetValidationLegSearchLimit(ctx);
            int seedsTried = 0;
            int noExpandCount = 0;
            int tooFewStopsCount = 0;
            int failedClosureCount = 0;
            int toursCreated = 0;
            var candList = new List<StopCandidate>();

            for (int sIdx = 0; sIdx < clusterStops.Count && seedsTried < MAX_FALLBACK_SEEDS; sIdx++)
            {
                var seed = clusterStops[sIdx];
                if (ctx.Served.Contains(seed.StopEntity) || !ctx.StopIndex.TryGetValue(seed.StopEntity, out int seedIdx) || !ctx.HasEdge[seedIdx])
                    continue;

                seedsTried++;
                var tour = new List<PlacedStop> { seed };
                var legLengths = new List<float>();
                var legEdgesList = new List<List<DirectedRoadEdge>>();
                var inTour = new HashSet<Entity> { seed.StopEntity };
                int currIdx = seedIdx;
                float totalLen = 0f;
                int fallbackMinStops = math.max(ABSOLUTE_MIN_STOPS, math.min(ctx.MinStops, 6));

                while (tour.Count < ctx.MaxStops)
                {
                    candList.Clear();
                    var currPos = ctx.Stops[currIdx].Position;

                    for (int k = 0; k < clusterStops.Count; k++)
                    {
                        var cand = clusterStops[k];
                        if (ctx.Served.Contains(cand.StopEntity) || inTour.Contains(cand.StopEntity))
                            continue;
                        if (!ctx.StopIndex.TryGetValue(cand.StopEntity, out int candGlobalIdx) || !ctx.HasEdge[candGlobalIdx])
                            continue;

                        float lb = math.distance(currPos, cand.Position);
                        if (lb <= FALLBACK_EXPAND_RADIUS)
                            candList.Add(new StopCandidate { Bound = lb, Index = k });
                    }

                    if (candList.Count == 0)
                        break;

                    candList.Sort((a, b) => a.Bound.CompareTo(b.Bound));

                    int bestIdx = -1;
                    int bestStopIdx = -1;
                    float bestDist = float.MaxValue;
                    float bestScore = float.MaxValue;
                    List<DirectedRoadEdge> bestLegEdges = null;
                    int probes = 0;
                    List<DirectedRoadEdge> prevLegEdges = legEdgesList.Count > 0 ? legEdgesList[legEdgesList.Count - 1] : null;

                    for (int c = 0; c < candList.Count && probes < MAX_FALLBACK_EXPAND_PROBES; c++)
                    {
                        if (candList[c].Bound >= bestScore)
                            break;

                        int k = candList[c].Index;
                        int candGlobalIdx = ctx.StopIndex[clusterStops[k].StopEntity];
                        probes++;

                        if (!TryLegWithEdges(ctx, currIdx, candGlobalIdx, math.min(legLimit, 5000f), out float legDist, out var legEdges))
                            continue;

                        if (IsImmediateStopReversal(ctx, currIdx, candGlobalIdx) ||
                            HasSelfOutAndBackReversal(legEdges))
                        {
                            continue;
                        }

                        if (prevLegEdges != null && HasOutAndBackEdgeReversal(prevLegEdges, legEdges))
                            continue;

                        if (tour.Count >= fallbackMinStops && totalLen + legDist > ctx.MaxRouteLength)
                            continue;

                        float score = legDist + GetStopLegReversalPenalty(ctx, currIdx, candGlobalIdx, legDist);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestDist = legDist;
                            bestIdx = k;
                            bestStopIdx = candGlobalIdx;
                            bestLegEdges = legEdges;
                        }
                    }

                    if (bestIdx < 0)
                        break;

                    var chosen = clusterStops[bestIdx];
                    tour.Add(chosen);
                    legLengths.Add(bestDist);
                    legEdgesList.Add(bestLegEdges);
                    inTour.Add(chosen.StopEntity);
                    totalLen += bestDist;
                    currIdx = bestStopIdx;
                }

                if (tour.Count == 1)
                {
                    noExpandCount++;
                    continue;
                }

                if (tour.Count < fallbackMinStops)
                {
                    tooFewStopsCount++;
                    continue;
                }

                bool closed = false;
                while (tour.Count >= fallbackMinStops)
                {
                    if (ctx.StopIndex.TryGetValue(tour[tour.Count - 1].StopEntity, out int lastIdx) &&
                        TryLegWithEdges(ctx, lastIdx, seedIdx, legLimit, out float returnDist, out var returnEdges) &&
                        !IsImmediateStopReversal(ctx, lastIdx, seedIdx) &&
                        !HasSelfOutAndBackReversal(returnEdges) &&
                        (legEdgesList.Count == 0 || !HasOutAndBackEdgeReversal(legEdgesList[legEdgesList.Count - 1], returnEdges)) &&
                        (legEdgesList.Count == 0 || !HasOutAndBackEdgeReversal(returnEdges, legEdgesList[0])) &&
                        totalLen + returnDist <= ctx.MaxRouteLength * 1.5f)
                    {
                        AcceptTour(ctx, tour);
                        toursCreated++;
                        closed = true;
                        log.Info($"Fallback Tour Created: Added legal fallback loop #{ctx.Tours.Count} with {tour.Count} stops ({(totalLen + returnDist) / 1000f:F1} km).");
                        break;
                    }

                    tour.RemoveAt(tour.Count - 1);
                    if (legLengths.Count > 0)
                    {
                        totalLen -= legLengths[legLengths.Count - 1];
                        legLengths.RemoveAt(legLengths.Count - 1);
                    }
                    if (legEdgesList.Count > 0)
                    {
                        legEdgesList.RemoveAt(legEdgesList.Count - 1);
                    }
                }

                if (!closed)
                    failedClosureCount++;
            }

            if (seedsTried > 0 && toursCreated == 0)
            {
                log.Info($"Fallback Cluster Summary: clusterStops={clusterStops.Count}, seedsTried={seedsTried}, created={toursCreated}, noFirstHop={noExpandCount}, stoppedUnder3={tooFewStopsCount}, failedReturnClosure={failedClosureCount}.");
            }
        }

        private void PrecomputeStopInfo(PlanContext ctx)
        {
            int n = ctx.Stops.Count;
            ctx.HasEdge = new bool[n];
            ctx.ServesForward = new bool[n];
            ctx.AlongTravel = new float[n];
            ctx.StopEdge = new DirectedRoadEdge[n];
            ctx.StopFromPos = new float3[n];

            for (int i = 0; i < n; i++)
            {
                var stop = ctx.Stops[i];
                ctx.StopIndex[stop.StopEntity] = i;

                bool fwd = StopServesEdgeForward(stop);
                ctx.ServesForward[i] = fwd;

                DirectedRoadEdge dEdge;
                if (!TryGetStopDirectedEdge(stop, fwd, out dEdge))
                    continue;

                ctx.HasEdge[i] = true;
                ctx.StopEdge[i] = dEdge;

                var curve = EntityManager.GetComponentData<Curve>(stop.RoadEntity);
                MathUtils.Distance(curve.m_Bezier, stop.Position, out float t);
                ctx.AlongTravel[i] = fwd ? t : 1f - t;

                float3 fp;
                ctx.StopFromPos[i] = ctx.NodePositions.TryGetValue(dEdge.FromNode, out fp) ? fp : stop.Position;
            }
        }

        private void AcceptTour(PlanContext ctx, List<PlacedStop> tour)
        {
            ctx.Tours.Add(tour);
            for (int t = 0; t < tour.Count; t++)
            {
                var st = tour[t].StopEntity;
                ctx.Served.Add(st);
                ctx.StopUseCount.TryGetValue(st, out int prev);
                ctx.StopUseCount[st] = prev + 1;
            }
        }

        // Number of stops (either side of the road) on a corridor's edges - a cheap upper bound on what a loop through it can serve.
        private int CorridorStopCount(PlanContext ctx, RoadCorridor corr)
        {
            int count = 0;
            for (int i = 0; i < corr.Segments.Count; i++)
            {
                var road = corr.Segments[i].RoadEntity;
                List<PlacedStop> list;
                if (ctx.EdgeForwardStops.TryGetValue(road, out list)) count += list.Count;
                if (ctx.EdgeBackwardStops.TryGetValue(road, out list)) count += list.Count;
            }
            return count;
        }

        // Count only the unserved stops along a corridor
        private int CorridorUnservedStopCount(PlanContext ctx, RoadCorridor corr)
        {
            int count = 0;
            for (int i = 0; i < corr.Segments.Count; i++)
            {
                var road = corr.Segments[i].RoadEntity;
                if (ctx.EdgeForwardStops.TryGetValue(road, out var listFwd))
                {
                    for (int k = 0; k < listFwd.Count; k++)
                        if (!ctx.Served.Contains(listFwd[k].StopEntity)) count++;
                }
                if (ctx.EdgeBackwardStops.TryGetValue(road, out var listRev))
                {
                    for (int k = 0; k < listRev.Count; k++)
                        if (!ctx.Served.Contains(listRev[k].StopEntity)) count++;
                }
            }
            return count;
        }

        // Straight-line distance between two graph nodes; a lower bound on any drive between them.
        private float NodeDistance(PlanContext ctx, Entity a, Entity b)
        {
            float3 pa, pb;
            if (!ctx.NodePositions.TryGetValue(a, out pa) || !ctx.NodePositions.TryGetValue(b, out pb))
                return 0f;
            return math.distance(pa, pb);
        }

        // ------------------------------------------------------------------
        // Phase 0: Bus Station Terminal Lines
        // Every passenger Bus Station gets dedicated neighborhood lines originating from platform bays
        // ------------------------------------------------------------------

        private struct HubAnchor
        {
            public PlacedStop Stop;
            public float3 StationPos;
            public int RoadProxyIdx;
            public List<DirectedRoadEdge> EntryEdges;
            public List<DirectedRoadEdge> ExitEdges;
        }

        private bool IsStationInDistrict(Entity stationEntity, float3 stationPos, Entity districtFilter)
        {
            if (districtFilter == Entity.Null)
                return true;

            if (EntityManager.HasComponent<Game.Areas.CurrentDistrict>(stationEntity) &&
                EntityManager.GetComponentData<Game.Areas.CurrentDistrict>(stationEntity).m_District == districtFilter)
            {
                return true;
            }

            Entity attachedRoad = Entity.Null;
            if (EntityManager.HasComponent<Game.Objects.Attached>(stationEntity))
                attachedRoad = EntityManager.GetComponentData<Game.Objects.Attached>(stationEntity).m_Parent;
            else if (EntityManager.HasComponent<Game.Common.Owner>(stationEntity))
                attachedRoad = EntityManager.GetComponentData<Game.Common.Owner>(stationEntity).m_Owner;

            if (attachedRoad != Entity.Null && IsRoadInDistrict(attachedRoad, districtFilter))
                return true;

            return IsPointInDistrict(districtFilter, stationPos);
        }

        private int FindNearestRoadStopIndex(PlanContext ctx, float3 position, float maxRadius, HashSet<Entity> excludedStopIds)
        {
            int bestIdx = -1;
            float bestDist = maxRadius;

            for (int i = 0; i < ctx.Stops.Count; i++)
            {
                var st = ctx.Stops[i];
                if (st.IsStationBay || !ctx.HasEdge[i])
                    continue;
                if (excludedStopIds != null && excludedStopIds.Contains(st.StopEntity))
                    continue;

                float d = math.distance(st.Position, position);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private void PlanHubConnectorLines(PlanContext ctx)
        {
            if (_depotFinder == null)
                return;

            var candidateHubs = new List<HubInfo>();
            var seenHubEntities = new HashSet<Entity>();

            if (_depotFinder.PassengerStations.IsCreated)
            {
                for (int i = 0; i < _depotFinder.PassengerStations.Length; i++)
                {
                    var info = _depotFinder.PassengerStations[i];
                    if (seenHubEntities.Add(info.HubEntity))
                        candidateHubs.Add(info);
                }
            }

            if (_depotFinder.BusStations.IsCreated)
            {
                for (int i = 0; i < _depotFinder.BusStations.Length; i++)
                {
                    Entity bs = _depotFinder.BusStations[i];
                    if (seenHubEntities.Add(bs) && EntityManager.HasComponent<Game.Objects.Transform>(bs))
                    {
                        candidateHubs.Add(new HubInfo
                        {
                            HubEntity = bs,
                            Position = EntityManager.GetComponentData<Game.Objects.Transform>(bs).m_Position,
                            IsStation = true
                        });
                    }
                }
            }

            if (candidateHubs.Count < 2)
                return;

            BuildPublicGraphLookups(ctx, out var publicEdgeMap, out var nodeInEdges, out var publicNodes);

            var anchors = new List<HubAnchor>();
            var usedAnchorPositions = new List<float3>();
            var usedStopIds = new HashSet<Entity>();

            for (int i = 0; i < candidateHubs.Count; i++)
            {
                var hub = candidateHubs[i];
                if (!EntityManager.Exists(hub.HubEntity))
                    continue;
                if (!IsStationInDistrict(hub.HubEntity, hub.Position, ctx.DistrictFilter))
                    continue;

                bool tooCloseToExistingHub = false;
                for (int p = 0; p < usedAnchorPositions.Count; p++)
                {
                    if (math.distance(hub.Position, usedAnchorPositions[p]) < 150f)
                    {
                        tooCloseToExistingHub = true;
                        break;
                    }
                }
                if (tooCloseToExistingHub)
                    continue;

                PlacedStop anchorStop = default;
                int proxyIdx = -1;
                List<DirectedRoadEdge> entryEdges = null;
                List<DirectedRoadEdge> exitEdges = null;
                bool foundStop = false;

                if (_depotFinder.StationToPlatforms.TryGetValue(hub.HubEntity, out var platforms) && platforms.Count > 0)
                {
                    for (int p = 0; p < platforms.Count; p++)
                    {
                        Entity bayEntity = platforms[p];
                        if (!EntityManager.Exists(bayEntity) || !EntityManager.HasComponent<Game.Objects.Transform>(bayEntity))
                            continue;

                        var tr = EntityManager.GetComponentData<Game.Objects.Transform>(bayEntity);
                        Entity attachedRoad = Entity.Null;
                        if (EntityManager.HasComponent<Game.Objects.Attached>(bayEntity))
                            attachedRoad = EntityManager.GetComponentData<Game.Objects.Attached>(bayEntity).m_Parent;
                        else if (EntityManager.HasComponent<Game.Common.Owner>(bayEntity))
                            attachedRoad = EntityManager.GetComponentData<Game.Common.Owner>(bayEntity).m_Owner;

                        if (!TryResolveBayPublicAccess(attachedRoad, publicEdgeMap, ctx.NodeOutEdges, nodeInEdges, publicNodes, out var resolvedEntries, out var resolvedExits))
                            continue;

                        anchorStop = new PlacedStop
                        {
                            StopEntity = bayEntity,
                            Position = tr.m_Position,
                            Forward = math.mul(tr.m_Rotation, new float3(0, 0, 1)),
                            RoadEntity = attachedRoad,
                            HubEntity = hub.HubEntity,
                            IsOutbound = true,
                            IsStationBay = true,
                            IsPreExisting = true
                        };
                        entryEdges = resolvedEntries;
                        exitEdges = resolvedExits;
                        proxyIdx = FindNearestRoadStopIndex(ctx, hub.Position, 450f, null);
                        foundStop = true;
                        break;
                    }
                }

                if (!foundStop)
                {
                    int roadStopIdx = FindNearestRoadStopIndex(ctx, hub.Position, 350f, usedStopIds);
                    if (roadStopIdx >= 0)
                    {
                        var st = ctx.Stops[roadStopIdx];
                        st.HubEntity = hub.HubEntity;
                        anchorStop = st;
                        proxyIdx = roadStopIdx;
                        foundStop = true;
                    }
                }

                if (foundStop)
                {
                    anchors.Add(new HubAnchor
                    {
                        Stop = anchorStop,
                        StationPos = hub.Position,
                        RoadProxyIdx = proxyIdx,
                        EntryEdges = entryEdges,
                        ExitEdges = exitEdges
                    });
                    usedAnchorPositions.Add(hub.Position);
                    usedStopIds.Add(anchorStop.StopEntity);
                }
            }

            if (anchors.Count < 2)
                return;

            int anchorsWithPortalEdges = 0;
            int anchorsWithProxy = 0;
            for (int i = 0; i < anchors.Count; i++)
            {
                if (anchors[i].ExitEdges != null && anchors[i].ExitEdges.Count > 0 &&
                    anchors[i].EntryEdges != null && anchors[i].EntryEdges.Count > 0)
                    anchorsWithPortalEdges++;
                if (anchors[i].RoadProxyIdx >= 0)
                    anchorsWithProxy++;
            }

            log.Info($"PlanHubConnectorLines: Linking {anchors.Count} transit hubs via direct express shuttle loop(s) (portalAccess={anchorsWithPortalEdges}, roadProxy={anchorsWithProxy})...");

            var unvisited = new HashSet<int>();
            for (int i = 0; i < anchors.Count; i++)
                unvisited.Add(i);

            int maxStops = math.max(ABSOLUTE_MIN_STOPS, ctx.MaxStops);
            float maxSearchDist = math.clamp(ctx.MaxRouteLength * 0.8f, 6000f, 20000f);

            int hubLinesCreated = 0;
            int fwdFailCount = 0;
            int revFailCount = 0;
            int lenFailCount = 0;
            var failSamples = new List<string>();

            int startIdx = 0;
            bool seedFromPrevious = false;
            while (unvisited.Count > 0)
            {
                if (!seedFromPrevious && !unvisited.Contains(startIdx))
                {
                    foreach (int idx in unvisited)
                    {
                        startIdx = idx;
                        break;
                    }
                }

                var loopIndices = new List<int> { startIdx };
                unvisited.Remove(startIdx);
                float totalLen = 0f;
                int currentIdx = startIdx;
                seedFromPrevious = false;

                while (unvisited.Count > 0 && loopIndices.Count < maxStops)
                {
                    int bestNext = -1;
                    float bestScore = float.MaxValue;
                    float bestDist = 0f;

                    var cur = anchors[currentIdx];
                    foreach (int candIdx in unvisited)
                    {
                        var cand = anchors[candIdx];
                        if (!TryHubAnchorLegLength(ctx, cur, cand, maxSearchDist, out float legDist))
                        {
                            fwdFailCount++;
                            if (failSamples.Count < 4)
                                failSamples.Add($"{cur.Stop.HubEntity.Index}(exits={cur.ExitEdges?.Count ?? 0},proxy={cur.RoadProxyIdx})->{cand.Stop.HubEntity.Index}(entries={cand.EntryEdges?.Count ?? 0},proxy={cand.RoadProxyIdx}) fwdFail(d={math.distance(cur.StationPos, cand.StationPos):F0}m)");
                            continue;
                        }

                        if (!TryHubAnchorLegLength(ctx, cand, anchors[startIdx], maxSearchDist, out float returnDist))
                        {
                            revFailCount++;
                            if (failSamples.Count < 4)
                                failSamples.Add($"{cand.Stop.HubEntity.Index}->{anchors[startIdx].Stop.HubEntity.Index} retFail(d={math.distance(cand.StationPos, anchors[startIdx].StationPos):F0}m)");
                            continue;
                        }

                        if (loopIndices.Count >= ABSOLUTE_MIN_STOPS && (totalLen + legDist + returnDist > ctx.MaxRouteLength))
                        {
                            lenFailCount++;
                            continue;
                        }

                        if (legDist < bestScore)
                        {
                            bestScore = legDist;
                            bestDist = legDist;
                            bestNext = candIdx;
                        }
                    }

                    if (bestNext < 0)
                        break;

                    loopIndices.Add(bestNext);
                    unvisited.Remove(bestNext);
                    totalLen += bestDist;
                    currentIdx = bestNext;
                }

                if (loopIndices.Count < 2)
                {
                    // Start a fresh unvisited seed if the previous transfer hub couldn't reach remaining unvisited hubs
                    continue;
                }

                // If only 2 hubs remain in this shuttle, add 1 midpoint curbside stop so it satisfies ABSOLUTE_MIN_STOPS (3)
                var tour = new List<PlacedStop>();
                for (int k = 0; k < loopIndices.Count; k++)
                {
                    tour.Add(anchors[loopIndices[k]].Stop);
                }

                int minHubStops = math.max(ABSOLUTE_MIN_STOPS, math.min(6, ctx.MinStops));
                if (tour.Count < minHubStops)
                {
                    PadHubConnectorTourToMinStops(ctx, anchors, loopIndices, tour, minHubStops);
                }

                if (tour.Count >= ABSOLUTE_MIN_STOPS)
                {
                    AcceptTour(ctx, tour);
                    ctx.HubConnectorTours.Add(tour);
                    hubLinesCreated++;
                    for (int k = 0; k < tour.Count; k++)
                    {
                        if (tour[k].IsStationBay)
                            ctx.ReservedPlatformBays.Add(tour[k].StopEntity);
                    }
                    log.Info($"PlanHubConnectorLines: Created Hub Connector Line #{ctx.Tours.Count} linking {loopIndices.Count} hubs ({tour.Count} stops, est. {totalLen / 1000f:F1} km).");
                }
                else
                {
                    break;
                }

                // Anchor any additional overflow hub loop to the last reached hub so hubs stay linked as a network
                startIdx = currentIdx;
                seedFromPrevious = true;
            }

            if (hubLinesCreated == 0)
            {
                log.Warn($"PlanHubConnectorLines: Created 0 hub lines across {anchors.Count} hubs (fwdFail={fwdFailCount}, retFail={revFailCount}, lenFail={lenFailCount}; samples: {string.Join("; ", failSamples)}).");
            }
        }

        private bool HasUsableCarLaneOnEdge(Entity edgeEntity)
        {
            if (edgeEntity == Entity.Null ||
                !EntityManager.Exists(edgeEntity) ||
                EntityManager.HasComponent<Game.Common.Deleted>(edgeEntity) ||
                !EntityManager.HasBuffer<Game.Net.SubLane>(edgeEntity))
            {
                return false;
            }

            var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(edgeEntity);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity subLane = subLanes[i].m_SubLane;
                if (subLane == Entity.Null ||
                    EntityManager.HasComponent<Game.Net.SlaveLane>(subLane) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(subLane))
                {
                    continue;
                }

                var carLane = EntityManager.GetComponentData<Game.Net.CarLane>(subLane);
                if ((carLane.m_Flags & (Game.Net.CarLaneFlags.SideConnection | Game.Net.CarLaneFlags.Forbidden)) != 0)
                    continue;

                if (EntityManager.HasComponent<PrefabRef>(subLane))
                {
                    Entity lp = EntityManager.GetComponentData<PrefabRef>(subLane).m_Prefab;
                    if (lp != Entity.Null && EntityManager.HasComponent<CarLaneData>(lp))
                    {
                        var cld = EntityManager.GetComponentData<CarLaneData>(lp);
                        if ((cld.m_RoadTypes & Game.Net.RoadTypes.Car) == 0)
                            continue;
                        if (cld.m_MaxSize != Game.Vehicles.SizeClass.Undefined &&
                            (int)cld.m_MaxSize < (int)Game.Vehicles.SizeClass.Large)
                            continue;
                    }
                }

                return true;
            }

            return false;
        }

        private static void BuildPublicGraphLookups(
            PlanContext ctx,
            out Dictionary<Entity, List<DirectedRoadEdge>> publicEdgeMap,
            out Dictionary<Entity, List<DirectedRoadEdge>> nodeInEdges,
            out HashSet<Entity> publicNodes)
        {
            publicEdgeMap = new Dictionary<Entity, List<DirectedRoadEdge>>();
            nodeInEdges = new Dictionary<Entity, List<DirectedRoadEdge>>();
            publicNodes = new HashSet<Entity>();
            if (ctx?.NodeOutEdges == null)
                return;

            foreach (var kv in ctx.NodeOutEdges)
            {
                publicNodes.Add(kv.Key);
                var edgesList = kv.Value;
                for (int e = 0; e < edgesList.Count; e++)
                {
                    var de = edgesList[e];
                    publicNodes.Add(de.ToNode);
                    if (!publicEdgeMap.TryGetValue(de.EdgeEntity, out var byEdge))
                    {
                        byEdge = new List<DirectedRoadEdge>();
                        publicEdgeMap[de.EdgeEntity] = byEdge;
                    }
                    byEdge.Add(de);

                    if (!nodeInEdges.TryGetValue(de.ToNode, out var inList))
                    {
                        inList = new List<DirectedRoadEdge>();
                        nodeInEdges[de.ToNode] = inList;
                    }
                    inList.Add(de);
                }
            }
        }

        private bool TryResolveBayPublicAccess(
            Entity attachedRoad,
            Dictionary<Entity, List<DirectedRoadEdge>> publicEdgeMap,
            Dictionary<Entity, List<DirectedRoadEdge>> nodeOutEdges,
            Dictionary<Entity, List<DirectedRoadEdge>> nodeInEdges,
            HashSet<Entity> publicNodes,
            out List<DirectedRoadEdge> entryEdges,
            out List<DirectedRoadEdge> exitEdges)
        {
            entryEdges = new List<DirectedRoadEdge>();
            exitEdges = new List<DirectedRoadEdge>();

            if (attachedRoad == Entity.Null ||
                !EntityManager.Exists(attachedRoad) ||
                !EntityManager.HasComponent<Edge>(attachedRoad))
            {
                return false;
            }

            if (publicEdgeMap.TryGetValue(attachedRoad, out var directEdges) && directEdges.Count > 0)
            {
                for (int i = 0; i < directEdges.Count; i++)
                {
                    entryEdges.Add(directEdges[i]);
                    exitEdges.Add(directEdges[i]);
                }
                return true;
            }

            var startEdge = EntityManager.GetComponentData<Edge>(attachedRoad);
            bool startOneWay = IsOneWayRoad(attachedRoad, out bool startForwardFlow);

            var exitSeenPublic = new HashSet<(Entity, Entity, Entity)>();
            var exitVisitedInternal = new HashSet<Entity> { attachedRoad };
            var exitQueue = new Queue<(Entity EdgeEnt, Entity ToNode)>();

            if (!startOneWay || startForwardFlow)
                exitQueue.Enqueue((attachedRoad, startEdge.m_End));
            if (!startOneWay || !startForwardFlow)
                exitQueue.Enqueue((attachedRoad, startEdge.m_Start));

            while (exitQueue.Count > 0 && exitVisitedInternal.Count <= 32)
            {
                var (curEdge, curNode) = exitQueue.Dequeue();
                if (curNode == Entity.Null || !EntityManager.Exists(curNode))
                    continue;

                HashSet<(Entity, Entity)> legalAtNode = null;
                bool hasLegalTable = _legalNodeTurns != null && _legalNodeTurns.TryGetValue(curNode, out legalAtNode) && legalAtNode.Count > 0;

                if (publicNodes.Contains(curNode) && nodeOutEdges != null && nodeOutEdges.TryGetValue(curNode, out var pubOuts))
                {
                    for (int p = 0; p < pubOuts.Count; p++)
                    {
                        var pubOut = pubOuts[p];
                        if (hasLegalTable && !legalAtNode.Contains((curEdge, pubOut.EdgeEntity)))
                            continue;

                        var key = (pubOut.EdgeEntity, pubOut.FromNode, pubOut.ToNode);
                        if (exitSeenPublic.Add(key))
                            exitEdges.Add(pubOut);
                    }
                }

                if (!EntityManager.HasBuffer<ConnectedEdge>(curNode))
                    continue;

                var connEdges = EntityManager.GetBuffer<ConnectedEdge>(curNode);
                for (int c = 0; c < connEdges.Length; c++)
                {
                    Entity nextEdge = connEdges[c].m_Edge;
                    if (nextEdge == curEdge ||
                        exitVisitedInternal.Contains(nextEdge) ||
                        publicEdgeMap.ContainsKey(nextEdge) ||
                        !EntityManager.Exists(nextEdge) ||
                        EntityManager.HasComponent<Game.Common.Deleted>(nextEdge) ||
                        !EntityManager.HasComponent<Edge>(nextEdge) ||
                        !HasUsableCarLaneOnEdge(nextEdge))
                    {
                        continue;
                    }

                    var nextEdgeComp = EntityManager.GetComponentData<Edge>(nextEdge);
                    bool oneWay = IsOneWayRoad(nextEdge, out bool forwardFlow);
                    Entity nextTo = Entity.Null;
                    if (nextEdgeComp.m_Start == curNode && (!oneWay || forwardFlow))
                        nextTo = nextEdgeComp.m_End;
                    else if (nextEdgeComp.m_End == curNode && (!oneWay || !forwardFlow))
                        nextTo = nextEdgeComp.m_Start;
                    else
                        continue;

                    if (hasLegalTable && !legalAtNode.Contains((curEdge, nextEdge)))
                        continue;

                    exitVisitedInternal.Add(nextEdge);
                    exitQueue.Enqueue((nextEdge, nextTo));
                }
            }

            if (exitEdges.Count == 0)
                return false;

            var entrySeenPublic = new HashSet<(Entity, Entity, Entity)>();
            var entryVisitedInternal = new HashSet<Entity> { attachedRoad };
            var entryQueue = new Queue<(Entity EdgeEnt, Entity FromNode)>();

            if (!startOneWay || startForwardFlow)
                entryQueue.Enqueue((attachedRoad, startEdge.m_Start));
            if (!startOneWay || !startForwardFlow)
                entryQueue.Enqueue((attachedRoad, startEdge.m_End));

            while (entryQueue.Count > 0 && entryVisitedInternal.Count <= 32)
            {
                var (curEdge, curNode) = entryQueue.Dequeue();
                if (curNode == Entity.Null || !EntityManager.Exists(curNode))
                    continue;

                HashSet<(Entity, Entity)> legalAtNode = null;
                bool hasLegalTable = _legalNodeTurns != null && _legalNodeTurns.TryGetValue(curNode, out legalAtNode) && legalAtNode.Count > 0;

                if (publicNodes.Contains(curNode) && nodeInEdges != null && nodeInEdges.TryGetValue(curNode, out var pubIns))
                {
                    for (int p = 0; p < pubIns.Count; p++)
                    {
                        var pubIn = pubIns[p];
                        if (hasLegalTable && !legalAtNode.Contains((pubIn.EdgeEntity, curEdge)))
                            continue;

                        var key = (pubIn.EdgeEntity, pubIn.FromNode, pubIn.ToNode);
                        if (entrySeenPublic.Add(key))
                            entryEdges.Add(pubIn);
                    }
                }

                if (!EntityManager.HasBuffer<ConnectedEdge>(curNode))
                    continue;

                var connEdges = EntityManager.GetBuffer<ConnectedEdge>(curNode);
                for (int c = 0; c < connEdges.Length; c++)
                {
                    Entity prevEdge = connEdges[c].m_Edge;
                    if (prevEdge == curEdge ||
                        entryVisitedInternal.Contains(prevEdge) ||
                        publicEdgeMap.ContainsKey(prevEdge) ||
                        !EntityManager.Exists(prevEdge) ||
                        EntityManager.HasComponent<Game.Common.Deleted>(prevEdge) ||
                        !EntityManager.HasComponent<Edge>(prevEdge) ||
                        !HasUsableCarLaneOnEdge(prevEdge))
                    {
                        continue;
                    }

                    var prevEdgeComp = EntityManager.GetComponentData<Edge>(prevEdge);
                    bool oneWay = IsOneWayRoad(prevEdge, out bool forwardFlow);
                    Entity prevFrom = Entity.Null;
                    if (prevEdgeComp.m_End == curNode && (!oneWay || forwardFlow))
                        prevFrom = prevEdgeComp.m_Start;
                    else if (prevEdgeComp.m_Start == curNode && (!oneWay || !forwardFlow))
                        prevFrom = prevEdgeComp.m_End;
                    else
                        continue;

                    if (hasLegalTable && !legalAtNode.Contains((prevEdge, curEdge)))
                        continue;

                    entryVisitedInternal.Add(prevEdge);
                    entryQueue.Enqueue((prevEdge, prevFrom));
                }
            }

            return entryEdges.Count > 0 && exitEdges.Count > 0;
        }

        private bool TryHubAnchorLegLength(PlanContext ctx, HubAnchor from, HubAnchor to, float maxSearchDist, out float bestDist)
        {
            bestDist = float.MaxValue;
            if (from.Stop.HubEntity != Entity.Null && from.Stop.HubEntity == to.Stop.HubEntity)
                return false;

            if (from.ExitEdges != null && from.ExitEdges.Count > 0 &&
                to.EntryEdges != null && to.EntryEdges.Count > 0)
            {
                bool found = false;
                for (int i = 0; i < from.ExitEdges.Count; i++)
                {
                    var ea = from.ExitEdges[i];
                    for (int j = 0; j < to.EntryEdges.Count; j++)
                    {
                        var eb = to.EntryEdges[j];
                        float candidateDist;
                        if (ea.EdgeEntity == eb.EdgeEntity && ea.FromNode == eb.FromNode)
                        {
                            candidateDist = ea.Length;
                        }
                        else
                        {
                            var path = FindShortestRoadPath(ea.ToNode, eb.FromNode, ea.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxSearchDist, false, eb.TangentAtFrom, ea.EdgeEntity, eb.EdgeEntity);
                            if (path == null)
                                continue;
                            candidateDist = ea.Length + PathLength(path) + eb.Length;
                        }

                        if (!found || candidateDist < bestDist)
                        {
                            bestDist = candidateDist;
                            found = true;
                        }
                    }
                }

                return found;
            }

            if (from.RoadProxyIdx >= 0 && to.RoadProxyIdx >= 0)
            {
                return TryLegLength(ctx, from.RoadProxyIdx, to.RoadProxyIdx, maxSearchDist, out bestDist);
            }

            return false;
        }

        private bool TryDirectedEdgeToStopLeg(
            PlanContext ctx,
            List<DirectedRoadEdge> exitEdges,
            int stopCtxIdx,
            float maxSearchDist,
            out float bestDist)
        {
            bestDist = float.MaxValue;
            if (exitEdges == null || exitEdges.Count == 0 || !ctx.HasEdge[stopCtxIdx])
                return false;

            var targetEdge = ctx.StopEdge[stopCtxIdx];
            bool found = false;
            for (int i = 0; i < exitEdges.Count; i++)
            {
                var ea = exitEdges[i];
                float candidateDist;
                if (ea.EdgeEntity == targetEdge.EdgeEntity && ea.FromNode == targetEdge.FromNode)
                {
                    candidateDist = ea.Length;
                }
                else
                {
                    var path = FindShortestRoadPath(ea.ToNode, targetEdge.FromNode, ea.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxSearchDist, false, targetEdge.TangentAtFrom, ea.EdgeEntity, targetEdge.EdgeEntity);
                    if (path == null)
                        continue;
                    candidateDist = ea.Length + PathLength(path) + targetEdge.Length;
                }

                if (!found || candidateDist < bestDist)
                {
                    bestDist = candidateDist;
                    found = true;
                }
            }
            return found;
        }

        private bool TryStopToDirectedEdgeLeg(
            PlanContext ctx,
            int stopCtxIdx,
            List<DirectedRoadEdge> entryEdges,
            float maxSearchDist,
            out float bestDist)
        {
            bestDist = float.MaxValue;
            if (entryEdges == null || entryEdges.Count == 0 || !ctx.HasEdge[stopCtxIdx])
                return false;

            var startEdge = ctx.StopEdge[stopCtxIdx];
            bool found = false;
            for (int i = 0; i < entryEdges.Count; i++)
            {
                var eb = entryEdges[i];
                float candidateDist;
                if (startEdge.EdgeEntity == eb.EdgeEntity && startEdge.FromNode == eb.FromNode)
                {
                    candidateDist = eb.Length;
                }
                else
                {
                    var path = FindShortestRoadPath(startEdge.ToNode, eb.FromNode, startEdge.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxSearchDist, false, eb.TangentAtFrom, startEdge.EdgeEntity, eb.EdgeEntity);
                    if (path == null)
                        continue;
                    candidateDist = startEdge.Length + PathLength(path) + eb.Length;
                }

                if (!found || candidateDist < bestDist)
                {
                    bestDist = candidateDist;
                    found = true;
                }
            }
            return found;
        }

        private void PlanStationHubLoops(PlanContext ctx, int minStopFloor = -1)
        {
            if (_depotFinder == null || _depotFinder.BusStations.Length == 0)
                return;

            BuildPublicGraphLookups(ctx, out var publicEdgeMap, out var nodeInEdges, out var publicNodes);
            int stationCount = _depotFinder.BusStations.Length;
            log.Info($"PlanStationHubLoops: Planning dedicated bus terminal lines for {stationCount} bus stations...");

            int totalStationLines = 0;
            int totalStationsServed = 0;

            for (int s = 0; s < stationCount; s++)
            {
                var stationEntity = _depotFinder.BusStations[s];
                if (!_depotFinder.StationToPlatforms.TryGetValue(stationEntity, out var platforms) || platforms.Count == 0)
                    continue;

                // Collect valid platform bay stops
                var platformStops = new List<PlacedStop>();
                for (int p = 0; p < platforms.Count; p++)
                {
                    var pEntity = platforms[p];
                    if (!EntityManager.Exists(pEntity) || !EntityManager.HasComponent<Game.Objects.Transform>(pEntity))
                        continue;

                    var tr = EntityManager.GetComponentData<Game.Objects.Transform>(pEntity);
                    float3 forward = math.mul(tr.m_Rotation, new float3(0, 0, 1));

                    Entity attachedRoad = Entity.Null;
                    if (EntityManager.HasComponent<Game.Objects.Attached>(pEntity))
                        attachedRoad = EntityManager.GetComponentData<Game.Objects.Attached>(pEntity).m_Parent;
                    else if (EntityManager.HasComponent<Game.Common.Owner>(pEntity))
                        attachedRoad = EntityManager.GetComponentData<Game.Common.Owner>(pEntity).m_Owner;

                    platformStops.Add(new PlacedStop
                    {
                        StopEntity = pEntity,
                        Position = tr.m_Position,
                        Forward = forward,
                        RoadEntity = attachedRoad,
                        HubEntity = stationEntity,
                        IsOutbound = true,
                        IsStationBay = true,
                        IsPreExisting = true
                    });
                }

                if (platformStops.Count == 0)
                    continue;

                float3 stationPos = platformStops[0].Position;
                if (EntityManager.HasComponent<Game.Objects.Transform>(stationEntity))
                {
                    stationPos = EntityManager.GetComponentData<Game.Objects.Transform>(stationEntity).m_Position;
                }

                // If scoped to a specific district, skip bus stations located outside the target district
                if (!IsStationInDistrict(stationEntity, stationPos, ctx.DistrictFilter))
                {
                    log.Info($"PlanStationHubLoops: Skipping Bus Station {stationEntity.Index} outside target district filter.");
                    continue;
                }

                // 1. Gather unserved candidate curbside stops within maxStationRadius of this station
                float maxStationRadius = math.min(2500f, ctx.MaxRouteLength * 0.30f);
                var candidateStops = new List<PlacedStop>();
                var candidateSet = new HashSet<Entity>();
                var stationUsedStops = new HashSet<Entity>();
                int unservedNearbyCount = 0;

                for (int i = 0; i < ctx.Stops.Count; i++)
                {
                    var stop = ctx.Stops[i];
                    if (stop.IsStationBay || !ctx.HasEdge[i] || candidateSet.Contains(stop.StopEntity))
                        continue;

                    ctx.StopUseCount.TryGetValue(stop.StopEntity, out int useCount);
                    if (useCount >= 3)
                        continue;

                    float dist = math.distance(stop.Position, stationPos);
                    if (dist <= maxStationRadius)
                    {
                        candidateStops.Add(stop);
                        candidateSet.Add(stop.StopEntity);
                        if (!ctx.Served.Contains(stop.StopEntity))
                            unservedNearbyCount++;
                    }
                }

                // Suppress any curbside stop that is within 80m of the station (right in front of the platform/driveway)
                for (int i = candidateStops.Count - 1; i >= 0; i--)
                {
                    var cs = candidateStops[i];
                    if (math.distance(cs.Position, stationPos) < 80f)
                    {
                        ctx.Served.Add(cs.StopEntity);
                        candidateSet.Remove(cs.StopEntity);
                        candidateStops.RemoveAt(i);
                        log.Info($"PlanStationHubLoops: Suppressed redundant curbside stop {cs.StopEntity.Index} within 80m of Bus Station {stationEntity.Index}.");
                    }
                }

                int effectiveMin = minStopFloor >= 0 ? minStopFloor : ctx.MinStops;
                int minHubStops = math.max(4, effectiveMin);
                if (candidateStops.Count < minHubStops - 1 || unservedNearbyCount == 0)
                {
                    log.Info($"PlanStationHubLoops: Bus Station {stationEntity.Index} at {stationPos} has only {candidateStops.Count} shareable/{unservedNearbyCount} unserved nearby stops within {maxStationRadius:F0}m (need {minHubStops - 1}); skipping dedicated lines.");
                    continue;
                }

                // Sort candidate stops prioritizing unserved stops near the station, then nearby shared stops
                candidateStops.Sort((a, b) =>
                {
                    float sa = math.distance(a.Position, stationPos) + (ctx.Served.Contains(a.StopEntity) ? 1000f : 0f);
                    float sb = math.distance(b.Position, stationPos) + (ctx.Served.Contains(b.StopEntity) ? 1000f : 0f);
                    return sa.CompareTo(sb);
                });

                int bayIndex = 0;
                int stationLinesCreated = 0;

                while (candidateStops.Count >= minHubStops - 1 && bayIndex < platformStops.Count)
                {
                    var bay = platformStops[bayIndex];
                    bayIndex++;

                    // Skip bays already assigned a line in an earlier pass, and leave Hub Connector bays dedicated when unused bays exist
                    if (ctx.Served.Contains(bay.StopEntity) ||
                        (platformStops.Count > 1 && ctx.ReservedPlatformBays.Contains(bay.StopEntity)))
                        continue;

                    bool hasBayAccess = TryResolveBayPublicAccess(bay.RoadEntity, publicEdgeMap, ctx.NodeOutEdges, nodeInEdges, publicNodes, out var bayEntries, out var bayExits);

                    candidateStops.Sort((a, b) =>
                    {
                        float sa = math.distance(a.Position, stationPos) +
                                   (ctx.Served.Contains(a.StopEntity) ? 900f : 0f) +
                                   (stationUsedStops.Contains(a.StopEntity) ? 700f : 0f);
                        float sb = math.distance(b.Position, stationPos) +
                                   (ctx.Served.Contains(b.StopEntity) ? 900f : 0f) +
                                   (stationUsedStops.Contains(b.StopEntity) ? 700f : 0f);
                        return sa.CompareTo(sb);
                    });

                    List<PlacedStop> bestTour = null;
                    HashSet<Entity> bestTourSet = null;
                    float bestFinalLength = 0f;
                    int maxBestStops = 0;
                    int returnFailures = 0;
                    int maxFirstStopTries = math.min(candidateStops.Count, 8);

                    for (int startCandIdx = 0; startCandIdx < maxFirstStopTries; startCandIdx++)
                    {
                        var firstStop = candidateStops[startCandIdx];
                        if (math.distance(bay.Position, firstStop.Position) > 1000f)
                            break;

                        int firstCandCtxIdx = ctx.StopIndex[firstStop.StopEntity];
                        float bayToFirstDist = math.distance(bay.Position, firstStop.Position) * 1.35f;
                        if (hasBayAccess && !TryDirectedEdgeToStopLeg(ctx, bayExits, firstCandCtxIdx, 2500f, out bayToFirstDist))
                            continue;

                        var tour = new List<PlacedStop> { bay };
                        var stepDists = new List<float>();
                        var stepEdges = new List<List<DirectedRoadEdge>>();
                        var tourSet = new HashSet<Entity>();

                        tour.Add(firstStop);
                        tourSet.Add(firstStop.StopEntity);

                        int currentCtxIdx = firstCandCtxIdx;
                        float3 currentPos = firstStop.Position;
                        float totalRoadDist = bayToFirstDist;

                        int maxStopsForThisTour = math.min(ctx.MaxStops - 1, candidateStops.Count);

                        for (int step = 1; step < maxStopsForThisTour; step++)
                        {
                            int bestIdx = -1;
                            float bestLegDist = float.MaxValue;
                            float bestEffectiveScore = float.MaxValue;
                            List<DirectedRoadEdge> bestLegEdges = null;
                            List<DirectedRoadEdge> prevStepEdges = stepEdges.Count > 0 ? stepEdges[stepEdges.Count - 1] : null;

                            for (int c = 0; c < candidateStops.Count; c++)
                            {
                                var cand = candidateStops[c];
                                if (tourSet.Contains(cand.StopEntity))
                                    continue;

                                float straightDist = math.distance(currentPos, cand.Position);
                                if (straightDist > 2000f || straightDist >= bestEffectiveScore)
                                    continue;

                                if (!ctx.StopIndex.TryGetValue(cand.StopEntity, out int candCtxIdx))
                                    continue;

                                // Calculate real driving distance along the road network in the legal travel direction
                                if (!TryLegWithEdges(ctx, currentCtxIdx, candCtxIdx, 2500f, out float legDist, out var legEdges))
                                    continue;

                                if (IsImmediateStopReversal(ctx, currentCtxIdx, candCtxIdx) ||
                                    HasSelfOutAndBackReversal(legEdges) ||
                                    (prevStepEdges != null && HasOutAndBackEdgeReversal(prevStepEdges, legEdges)))
                                {
                                    continue;
                                }

                                ctx.StopUseCount.TryGetValue(cand.StopEntity, out int candUseCount);
                                float penalty = (ctx.Served.Contains(cand.StopEntity) ? (700f + candUseCount * 350f) : 0f) +
                                                (stationUsedStops.Contains(cand.StopEntity) ? 600f : 0f) +
                                                GetStopLegReversalPenalty(ctx, currentCtxIdx, candCtxIdx, legDist);
                                float effectiveScore = legDist + penalty;

                                if (effectiveScore < bestEffectiveScore)
                                {
                                    bestEffectiveScore = effectiveScore;
                                    bestLegDist = legDist;
                                    bestIdx = c;
                                    bestLegEdges = legEdges;
                                }
                            }

                            if (bestIdx < 0)
                                break;

                            var chosen = candidateStops[bestIdx];

                            // Estimated distance from chosen stop back to the station platform bay
                            float returnDistEst = math.distance(chosen.Position, bay.Position) * 1.35f;

                            // Check if adding this stop would push the total route length beyond MaxRouteLength
                            if (tour.Count >= minHubStops && (totalRoadDist + bestLegDist + returnDistEst > ctx.MaxRouteLength))
                            {
                                break;
                            }

                            tour.Add(chosen);
                            stepDists.Add(bestLegDist);
                            stepEdges.Add(bestLegEdges);
                            tourSet.Add(chosen.StopEntity);
                            totalRoadDist += bestLegDist;

                            currentPos = chosen.Position;
                            currentCtxIdx = ctx.StopIndex[chosen.StopEntity];
                        }

                        if (tour.Count > maxBestStops)
                            maxBestStops = tour.Count;

                        if (tour.Count >= minHubStops)
                        {
                            int firstCtxIdx = ctx.StopIndex[firstStop.StopEntity];
                            bool closed = false;
                            while (tour.Count >= minHubStops)
                            {
                                int tailIdx = ctx.StopIndex[tour[tour.Count - 1].StopEntity];
                                float returnLegDist = 0f;
                                bool canClose;
                                if (hasBayAccess && bayEntries.Count > 0)
                                {
                                    canClose = TryStopToDirectedEdgeLeg(ctx, tailIdx, bayEntries, 4500f, out returnLegDist);
                                }
                                else
                                {
                                    canClose = TryLegWithEdges(ctx, tailIdx, firstCtxIdx, 4500f, out returnLegDist, out var returnEdges) &&
                                               !IsImmediateStopReversal(ctx, tailIdx, firstCtxIdx) &&
                                               !HasSelfOutAndBackReversal(returnEdges) &&
                                               (stepEdges.Count == 0 || !HasOutAndBackEdgeReversal(stepEdges[stepEdges.Count - 1], returnEdges));
                                }
                                if (canClose && (totalRoadDist + returnLegDist <= ctx.MaxRouteLength || tour.Count == minHubStops))
                                {
                                    bestTour = tour;
                                    bestTourSet = tourSet;
                                    bestFinalLength = totalRoadDist + returnLegDist;
                                    closed = true;
                                    break;
                                }

                                var popped = tour[tour.Count - 1];
                                tour.RemoveAt(tour.Count - 1);
                                tourSet.Remove(popped.StopEntity);
                                if (stepDists.Count > 0)
                                {
                                    totalRoadDist -= stepDists[stepDists.Count - 1];
                                    stepDists.RemoveAt(stepDists.Count - 1);
                                }
                                if (stepEdges.Count > 0)
                                {
                                    stepEdges.RemoveAt(stepEdges.Count - 1);
                                }
                            }

                            if (closed)
                                break;

                            returnFailures++;
                        }
                    }

                    bool hasDistinctStopForStation = false;
                    if (bestTourSet != null)
                    {
                        foreach (var st in bestTourSet)
                        {
                            if (!stationUsedStops.Contains(st))
                            {
                                hasDistinctStopForStation = true;
                                break;
                            }
                        }
                    }

                    if (bestTour != null && hasDistinctStopForStation)
                    {
                        AcceptTour(ctx, bestTour);
                        ctx.Served.Add(bay.StopEntity);

                        // Mark station usage and retire only stops at the sharing cap so subsequent bays share trunks if needed
                        foreach (var st in bestTourSet)
                            stationUsedStops.Add(st);
                        candidateStops.RemoveAll(s => ctx.StopUseCount.TryGetValue(s.StopEntity, out int uc) && uc >= 3);

                        stationLinesCreated++;
                        totalStationLines++;
                        log.Info($"PlanStationHubLoops: Created Station Line #{ctx.Tours.Count} for Bus Station {stationEntity.Index} with {bestTour.Count} stops (Bay {bay.StopEntity.Index} as Origin/Terminal, Est. Road Length: {bestFinalLength / 1000f:F1} km).");
                    }
                    else
                    {
                        log.Info($"PlanStationHubLoops: Bus Station {stationEntity.Index} bay {bay.StopEntity.Index} could not form >= {minHubStops} stop line (candidates={candidateStops.Count}, bestChain={maxBestStops}, returnFails={returnFailures}).");
                        break;
                    }
                }

                if (stationLinesCreated > 0)
                    totalStationsServed++;
            }

            log.Info($"PlanStationHubLoops Complete: Successfully planned {totalStationLines} bus terminal lines across {totalStationsServed} of {stationCount} bus stations.");
        }

        // ------------------------------------------------------------------
        // Phase A: paired arterial couplets (two parallel corridors joined into one loop)
        // ------------------------------------------------------------------

        private void PlanTrunkCouplets(PlanContext ctx, int minStopFloor = -1)
        {
            var used = ctx.UsedCorridors ?? new HashSet<int>();
            var corridors = ctx.Corridors;
            int minPairStops = math.max(ABSOLUTE_MIN_STOPS, minStopFloor >= 0 ? minStopFloor : ctx.MinStops);

            var stopCounts = new int[corridors.Count];
            for (int c = 0; c < corridors.Count; c++)
                stopCounts[c] = corridors[c].Segments.Count > 0 ? CorridorStopCount(ctx, corridors[c]) : 0;

            for (int i = 0; i < corridors.Count; i++)
            {
                if (used.Contains(i))
                    continue;

                var corrA = corridors[i];
                if (corrA.TotalLength < 250.0f || corrA.Segments.Count == 0)
                    continue;

                float3 pStartA = GetCorridorEndpoint(corrA, true);
                float3 pEndA = GetCorridorEndpoint(corrA, false);
                float3 dirA = math.normalizesafe(new float3(pEndA.x - pStartA.x, 0f, pEndA.z - pStartA.z));
                float3 midA = (pStartA + pEndA) * 0.5f;

                // Candidate partners: roughly parallel, 60-500 m to the side. Nearest first.
                var partners = new List<StopCandidate>();
                for (int j = i + 1; j < corridors.Count; j++)
                {
                    if (used.Contains(j))
                        continue;

                    var corrB = corridors[j];
                    if (corrB.TotalLength < 250.0f || corrB.Segments.Count == 0)
                        continue;

                    // Even serving every stop on both corridors could not make a line
                    if (stopCounts[i] + stopCounts[j] < minPairStops)
                        continue;

                    // Skip pairing if both corridors are already fully served
                    if (CorridorUnservedStopCount(ctx, corrA) == 0 && CorridorUnservedStopCount(ctx, corrB) == 0)
                        continue;

                    float3 pStartB = GetCorridorEndpoint(corrB, true);
                    float3 pEndB = GetCorridorEndpoint(corrB, false);
                    float3 dirB = math.normalizesafe(new float3(pEndB.x - pStartB.x, 0f, pEndB.z - pStartB.z));
                    float3 midB = (pStartB + pEndB) * 0.5f;

                    if (math.abs(math.dot(dirA, dirB)) < 0.70f)
                        continue;

                    float3 delta = midB - midA;
                    float3 latVec = delta - dirA * math.dot(delta, dirA);
                    float latDist = math.length(new float2(latVec.x, latVec.z));
                    if (latDist >= 60.0f && latDist <= 500.0f)
                        partners.Add(new StopCandidate { Bound = latDist, Index = j });
                }
                partners.Sort((a, b) => a.Bound.CompareTo(b.Bound));

                int tries = math.min(partners.Count, 4);
                for (int p = 0; p < tries; p++)
                {
                    int j = partners[p].Index;
                    var corrB = corridors[j];
                    float3 pStartB = GetCorridorEndpoint(corrB, true);
                    float3 pEndB = GetCorridorEndpoint(corrB, false);
                    float3 dirB = math.normalizesafe(new float3(pEndB.x - pStartB.x, 0f, pEndB.z - pStartB.z));

                    List<DirectedRoadEdge> bestCycle = null;
                    float bestLen = float.MaxValue;

                    // Try driving A both ways. B is always driven AGAINST A (that is what makes it a couplet),
                    // whichever way B's own chain happens to be stored. One-way streets reject the wrong
                    // orientation in ValidateCycle.
                    for (int orient = 0; orient < 2; orient++)
                    {
                        bool aFwd = (orient == 0);
                        float3 headingA = aFwd ? dirA : -dirA;
                        bool bFwd = math.dot(dirB, -headingA) >= 0f;

                        var chainA = GetCorridorDirectedEdges(corrA, aFwd);
                        var chainB = GetCorridorDirectedEdges(corrB, bFwd);
                        if (chainA.Count == 0 || chainB.Count == 0)
                            continue;

                        var lastA = chainA[chainA.Count - 1];
                        var firstB = chainB[0];
                        var lastB = chainB[chainB.Count - 1];
                        var firstA = chainA[0];

                        // The cross streets must be short; skip hopeless pairs before any path search
                        if (NodeDistance(ctx, lastA.ToNode, firstB.FromNode) > 2000f || NodeDistance(ctx, lastB.ToNode, firstA.FromNode) > 2000f)
                            continue;

                        var cross1 = FindShortestRoadPath(lastA.ToNode, firstB.FromNode, lastA.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, 2000f, false, firstB.TangentAtFrom, lastA.EdgeEntity, firstB.EdgeEntity);
                        var cross2 = FindShortestRoadPath(lastB.ToNode, firstA.FromNode, lastB.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, 2000f, false, firstA.TangentAtFrom, lastB.EdgeEntity, firstA.EdgeEntity);
                        if (cross1 == null || cross2 == null)
                            continue;

                        var cycle = Concat(chainA, cross1, chainB, cross2);
                        float len;
                        if (!ValidateCycle(cycle, ctx.NodeOutEdges, out len, ctx.MaxRouteLength))
                            continue;

                        if (len < bestLen)
                        {
                            bestLen = len;
                            bestCycle = cycle;
                        }
                    }

                    if (bestCycle == null)
                        continue;

                    var tour = BuildTourFromRoadCycle(bestCycle, ctx.EdgeForwardStops, ctx.EdgeBackwardStops, ctx.MaxStops);
                    // Stops sit on one kerb per direction, so a couplet can end up with very few stops for its length.
                    // Such a pair is left to the other phases rather than becoming a long line with huge gaps.
                    if (tour.Count >= minPairStops && bestLen / tour.Count <= MAX_AVG_STOP_SPACING)
                    {
                        AcceptTour(ctx, tour);
                        used.Add(i);
                        used.Add(j);
                        log.Info($"Built Paired Arterial Trunk Line #{ctx.Tours.Count} ({corrA.TotalLength:F0}m & {corridors[j].TotalLength:F0}m, {tour.Count} stops, loop {bestLen:F0}m, lateral sep: {partners[p].Bound:F0}m)");
                        break;
                    }
                }
            }

            ctx.UsedCorridors = used;
        }

        // ------------------------------------------------------------------
        // Phase B: out-and-back loops along a single two-way corridor
        // ------------------------------------------------------------------

        private void PlanSingleCorridorLoops(PlanContext ctx, int minStopFloor = -1)
        {
            var used = ctx.UsedCorridors;
            var corridors = ctx.Corridors;

            for (int i = 0; i < corridors.Count; i++)
            {
                if (used.Contains(i))
                    continue;

                var corr = corridors[i];
                if (corr.TotalLength < 180.0f || corr.Segments.Count == 0)
                    continue;

                // Skip corridor if all its stops are already served
                if (CorridorUnservedStopCount(ctx, corr) == 0)
                    continue;

                // Never drive backwards on one-way streets
                bool isTwoWay = true;
                for (int s = 0; s < corr.Segments.Count; s++)
                {
                    if (IsOneWayRoad(corr.Segments[s].RoadEntity, out _))
                    {
                        isTwoWay = false;
                        break;
                    }
                }
                if (!isTwoWay)
                    continue;

                var chainFwd = GetCorridorDirectedEdges(corr, true);
                var chainRev = GetCorridorDirectedEdges(corr, false);
                if (chainFwd.Count == 0 || chainRev.Count == 0)
                    continue;

                var lastFwd = chainFwd[chainFwd.Count - 1];
                var firstRev = chainRev[0];
                var lastRev = chainRev[chainRev.Count - 1];
                var firstFwd = chainFwd[0];

                // Turnarounds: at a dead end the bus turns in place; elsewhere it needs a real loop
                var endTurn = FindShortestRoadPath(lastFwd.ToNode, firstRev.FromNode, lastFwd.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, 2500f, false, firstRev.TangentAtFrom, lastFwd.EdgeEntity, firstRev.EdgeEntity);
                var startTurn = FindShortestRoadPath(lastRev.ToNode, firstFwd.FromNode, lastRev.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, 2500f, false, firstFwd.TangentAtFrom, lastRev.EdgeEntity, firstFwd.EdgeEntity);
                if (endTurn == null || startTurn == null)
                    continue;

                var cycle = Concat(chainFwd, endTurn, chainRev, startTurn);
                float len;
                if (!ValidateCycle(cycle, ctx.NodeOutEdges, out len, ctx.MaxRouteLength))
                    continue;

                var tour = BuildTourFromRoadCycle(cycle, ctx.EdgeForwardStops, ctx.EdgeBackwardStops, ctx.MaxStops);
                // Corridors with fewer than minSingleStops are left for neighbourhood feeder chaining (Phase C).
                int minSingleStops = math.max(ABSOLUTE_MIN_STOPS, minStopFloor >= 0 ? minStopFloor : ctx.MinStops);
                if (tour.Count >= minSingleStops && len / tour.Count <= MAX_AVG_STOP_SPACING)
                {
                    AcceptTour(ctx, tour);
                    used.Add(i);
                    log.Info($"Built Single-Corridor Arterial Line #{ctx.Tours.Count} ({corr.TotalLength:F0}m, {tour.Count} stops, loop {len:F0}m)");
                }
            }
        }

        // ------------------------------------------------------------------
        // Phase C: neighbourhood feeder loops (nearest-next-stop chains that close back to the start)
        // ------------------------------------------------------------------

        private void PlanFeederLoops(PlanContext ctx, int minStopFloor = -1)
        {
            var stops = ctx.Stops;
            int maxChain = math.max(ABSOLUTE_MIN_STOPS, ctx.MaxStops);

            for (int s = 0; s < stops.Count; s++)
            {
                var seed = stops[s];
                if (ctx.Served.Contains(seed.StopEntity) || ctx.FailedSeeds.Contains(seed.StopEntity))
                    continue;
                if (!ctx.HasEdge[s])
                {
                    ctx.FailedSeeds.Add(seed.StopEntity);
                    continue;
                }

                var seedD = ctx.StopEdge[s];
                float3 seedFromPos = ctx.StopFromPos[s];

                var legs = new List<List<DirectedRoadEdge>>();
                legs.Add(new List<DirectedRoadEdge> { seedD });
                var legStopIds = new List<Entity> { seed.StopEntity };
                var chainStops = new HashSet<Entity> { seed.StopEntity };

                float length = seedD.Length;
                Entity currNode = seedD.ToNode;
                float3 currHeading = seedD.TangentAtTo;
                var currEdge = seedD;

                for (int step = 0; step < maxChain - 1; step++)
                {
                    if (!SelectNextLoopChainStop(
                            ctx, currNode, currHeading, currEdge.EdgeEntity, seedFromPos, length,
                            3000f, chainStops,
                            out int bestIdx, out float bestCost, out List<DirectedRoadEdge> bestPath))
                    {
                        break;
                    }

                    var leg = new List<DirectedRoadEdge>(bestPath);
                    leg.Add(ctx.StopEdge[bestIdx]);
                    legs.Add(leg);
                    legStopIds.Add(stops[bestIdx].StopEntity);
                    chainStops.Add(stops[bestIdx].StopEntity);

                    length += bestCost + ctx.StopEdge[bestIdx].Length;
                    var lastEdge = leg[leg.Count - 1];
                    currNode = lastEdge.ToNode;
                    currHeading = lastEdge.TangentAtTo;
                    currEdge = lastEdge;
                }

                // Close the loop back to the seed. If that is impossible or too long, drop the last stop and retry.
                float closingLimit = math.clamp(ctx.MaxRouteLength * 0.5f, FEEDER_CLOSING_LIMIT, 10000f);
                List<DirectedRoadEdge> acceptedCycle = null;
                while (true)
                {
                    var returnPath = FindShortestRoadPath(currNode, seedD.FromNode, currHeading, ctx.NodeOutEdges, ctx.NodePositions, closingLimit, false, seedD.TangentAtFrom, currEdge.EdgeEntity, seedD.EdgeEntity);
                    if (returnPath != null)
                    {
                        var cycle = new List<DirectedRoadEdge>();
                        for (int l = 0; l < legs.Count; l++)
                            cycle.AddRange(legs[l]);
                        cycle.AddRange(returnPath);

                        float len;
                        if (ValidateCycle(cycle, ctx.NodeOutEdges, out len, ctx.MaxRouteLength))
                        {
                            acceptedCycle = cycle;
                            break;
                        }
                    }

                    if (legs.Count <= 1)
                        break;

                    chainStops.Remove(legStopIds[legStopIds.Count - 1]);
                    legStopIds.RemoveAt(legStopIds.Count - 1);
                    legs.RemoveAt(legs.Count - 1);
                    var prevLeg = legs[legs.Count - 1];
                    currNode = prevLeg[prevLeg.Count - 1].ToNode;
                    currHeading = prevLeg[prevLeg.Count - 1].TangentAtTo;
                    currEdge = prevLeg[prevLeg.Count - 1];
                }

                if (acceptedCycle == null)
                {
                    ctx.FailedSeeds.Add(seed.StopEntity);
                    continue;
                }

                var tour = BuildTourFromRoadCycle(acceptedCycle, ctx.EdgeForwardStops, ctx.EdgeBackwardStops, ctx.MaxStops);
                int minFeederStops = math.max(ABSOLUTE_MIN_STOPS, minStopFloor >= 0 ? minStopFloor : ctx.MinStops);
                if (tour.Count >= minFeederStops)
                {
                    AcceptTour(ctx, tour);
                    log.Info($"Built Neighborhood Feeder Loop #{ctx.Tours.Count} with {tour.Count} stops.");
                }
                else
                {
                    ctx.FailedSeeds.Add(seed.StopEntity);
                }
            }
        }

        // ------------------------------------------------------------------
        // Phase D: a stop on a road an existing tour already drives -> insert it in driving order
        // ------------------------------------------------------------------

        private int FindSameEdgeInsertIndex(PlanContext ctx, List<PlacedStop> tour, int stopIdx)
        {
            var stop = ctx.Stops[stopIdx];
            bool fwd = ctx.ServesForward[stopIdx];
            float sNew = ctx.AlongTravel[stopIdx];
            int lastMatch = -1;

            for (int i = 0; i < tour.Count; i++)
            {
                var a = tour[i];
                if (a.RoadEntity != stop.RoadEntity)
                    continue;

                int ai;
                if (!ctx.StopIndex.TryGetValue(a.StopEntity, out ai) || ctx.ServesForward[ai] != fwd)
                    continue;

                if (ctx.AlongTravel[ai] > sNew)
                    return i;          // the new stop lies upstream of this one
                lastMatch = i;
            }
            return lastMatch >= 0 ? lastMatch + 1 : -1;
        }

        private void PlanDirectInsertions(PlanContext ctx)
        {
            for (int s = 0; s < ctx.Stops.Count; s++)
            {
                var stop = ctx.Stops[s];
                if (ctx.Served.Contains(stop.StopEntity) || !ctx.HasEdge[s])
                    continue;

                for (int ti = 0; ti < ctx.Tours.Count; ti++)
                {
                    var tour = ctx.Tours[ti];
                    if (tour.Count >= ctx.MaxStops + 2 || IsHubConnectorExpressTour(ctx, tour))
                        continue;

                    int at = FindSameEdgeInsertIndex(ctx, tour, s);
                    if (at < 0)
                        continue;

                    if (tour.Count > 0 && tour[0].IsStationBay && at == 0)
                        at = 1;

                    tour.Insert(at, stop);
                    ctx.Served.Add(stop.StopEntity);
                    ctx.StopUseCount.TryGetValue(stop.StopEntity, out int prevUse);
                    ctx.StopUseCount[stop.StopEntity] = prevUse + 1;
                    break;
                }
            }
        }

        // ------------------------------------------------------------------
        // Phase E: leftover stops get a tiny loop of their own
        // ------------------------------------------------------------------

        private void PlanResidualLoops(PlanContext ctx, int minStopFloor = -1)
        {
            for (int s = 0; s < ctx.Stops.Count; s++)
            {
                var seed = ctx.Stops[s];
                if (ctx.Served.Contains(seed.StopEntity) || !ctx.HasEdge[s])
                    continue;

                var seedD = ctx.StopEdge[s];
                float maxReturn = math.clamp(ctx.MaxRouteLength * 0.6f, 5000f, 8000f);
                var returnPath = FindShortestRoadPath(seedD.ToNode, seedD.FromNode, seedD.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxReturn, false, seedD.TangentAtFrom, seedD.EdgeEntity, seedD.EdgeEntity);
                if (returnPath == null || returnPath.Count == 0)
                    continue;

                var cycle = new List<DirectedRoadEdge> { seedD };
                cycle.AddRange(returnPath);

                float len;
                if (!ValidateCycle(cycle, ctx.NodeOutEdges, out len, ctx.MaxRouteLength))
                    continue;

                var tour = BuildTourFromRoadCycle(cycle, ctx.EdgeForwardStops, ctx.EdgeBackwardStops, ctx.MaxStops);
                int minResidualStops = math.max(ABSOLUTE_MIN_STOPS, minStopFloor >= 0 ? minStopFloor : ctx.MinStops);
                if (tour.Count >= minResidualStops)
                {
                    AcceptTour(ctx, tour);
                    log.Info($"Built Residual Feeder Loop #{ctx.Tours.Count} with {tour.Count} stops.");
                }
            }
        }

        // Dissolves undersized tours (< minStopFloor), iteratively absorbing their stops into nearby tours when possible
        private void ConsolidateSmallTours(PlanContext ctx, int minStopFloor = -1)
        {
            int minAllowed = math.max(ABSOLUTE_MIN_STOPS, minStopFloor >= 0 ? minStopFloor : ctx.MinStops);
            const int CONSOLIDATION_SHORTLIST = 6;
            float routeLengthLimit = ctx.MaxRouteLength * 1.35f;
            var retainedTours = new HashSet<List<PlacedStop>>();

            for (int pass = 0; pass < 2; pass++)
            {
                bool dissolvedAny = false;

                // Pick smallest undersized non-terminal / non-hub-express tour first each time
                var smallIndices = new List<int>();
                for (int ti = 0; ti < ctx.Tours.Count; ti++)
                {
                    var tour = ctx.Tours[ti];
                    if (tour.Count < minAllowed &&
                        !retainedTours.Contains(tour) &&
                        !IsHubConnectorExpressTour(ctx, tour) &&
                        !(tour.Count > 0 && tour[0].IsStationBay))
                    {
                        smallIndices.Add(ti);
                    }
                }
                smallIndices.Sort((a, b) => ctx.Tours[a].Count.CompareTo(ctx.Tours[b].Count));

                var dissolvedSet = new HashSet<int>();
                for (int idx = 0; idx < smallIndices.Count; idx++)
                {
                    int ti = smallIndices[idx];
                    if (dissolvedSet.Contains(ti))
                        continue;

                    var tour = ctx.Tours[ti];
                    // Allow wider merge radius for tiny (< 6 stop) fragments so they collapse into nearby lines
                    bool isTiny = tour.Count < 6;
                    float straightRadius = isTiny ? 4000f : 2200f;
                    float maxDetour = isTiny ? 5500f : 2800f;
                    int absorptionMaxStops = math.min(60, math.max(ctx.MaxStops + 8, minAllowed + 6));
                    var remainingStops = new List<PlacedStop>(tour);
                    var rollbacks = new List<(int TourIdx, PlacedStop Stop)>();
                    bool madeProgress = true;

                    // Iteratively absorb stops so chained stops on a branch can attach sequentially once an anchor joins a line
                    while (remainingStops.Count > 0 && madeProgress)
                    {
                        madeProgress = false;
                        for (int s = remainingStops.Count - 1; s >= 0; s--)
                        {
                            var stop = remainingStops[s];
                            if (TryAbsorbStopIntoBestTour(
                                    ctx, ti, stop, minAllowed, absorptionMaxStops,
                                    straightRadius, maxDetour, routeLengthLimit, CONSOLIDATION_SHORTLIST,
                                    dissolvedSet, out int targetTourIdx, out int insertPos, out bool alreadyOnTarget))
                            {
                                if (!alreadyOnTarget)
                                {
                                    ctx.Tours[targetTourIdx].Insert(insertPos, stop);
                                    rollbacks.Add((targetTourIdx, stop));
                                    ctx.Served.Add(stop.StopEntity);
                                    ctx.StopUseCount.TryGetValue(stop.StopEntity, out int prevUse);
                                    ctx.StopUseCount[stop.StopEntity] = prevUse + 1;
                                }
                                remainingStops.RemoveAt(s);
                                madeProgress = true;
                            }
                        }
                    }

                    // Keep genuinely isolated sub-MinStops loops only if >= minRetainStops still remain AND nothing could finish merging cleanly.
                    // Never retain a 3-5 stop non-hub tour when MinStops >= 6; dissolve it so its stops either join real lines or stay unserved cleanly.
                    int minRetainStops = math.max(ABSOLUTE_MIN_STOPS, math.min(minAllowed, 6));
                    if (remainingStops.Count >= minRetainStops)
                    {
                        for (int r = rollbacks.Count - 1; r >= 0; r--)
                        {
                            var rb = rollbacks[r];
                            if (rb.TourIdx >= 0 && rb.TourIdx < ctx.Tours.Count)
                            {
                                ctx.Tours[rb.TourIdx].Remove(rb.Stop);
                            }
                        }
                        for (int s = 0; s < tour.Count; s++)
                        {
                            UnserveStopIfOrphaned(ctx, tour[s].StopEntity, -1);
                        }
                        retainedTours.Add(tour);
                        log.Info($"ConsolidateSmallTours: Retained isolated small tour #{ti + 1} with {tour.Count} stops because {remainingStops.Count} stop(s) could not be merged into distant lines.");
                        continue;
                    }

                    dissolvedSet.Add(ti);
                    dissolvedAny = true;
                    log.Info($"ConsolidateSmallTours: Dissolved small tour #{ti + 1} with {tour.Count} stops (absorbed={tour.Count - remainingStops.Count}, unabsorbedRemainder={remainingStops.Count}).");
                }

                if (dissolvedSet.Count > 0)
                {
                    var dissolvedStops = new List<PlacedStop>();
                    var sortedDesc = new List<int>(dissolvedSet);
                    sortedDesc.Sort((a, b) => b.CompareTo(a));
                    for (int k = 0; k < sortedDesc.Count; k++)
                    {
                        int ti = sortedDesc[k];
                        dissolvedStops.AddRange(ctx.Tours[ti]);
                        ctx.Tours.RemoveAt(ti);
                    }
                    for (int s = 0; s < dissolvedStops.Count; s++)
                    {
                        UnserveStopIfOrphaned(ctx, dissolvedStops[s].StopEntity, -1);
                    }
                }

                if (!dissolvedAny)
                    break;
            }
        }

        private bool TryAbsorbStopIntoBestTour(
            PlanContext ctx,
            int sourceTourIdx,
            PlacedStop stop,
            int minAllowed,
            int absorptionMaxStops,
            float maxStraightRadius,
            float maxDetour,
            float routeLengthLimit,
            int shortlistCount,
            HashSet<int> dissolvedSet,
            out int bestTourIdx,
            out int bestInsertPos,
            out bool alreadyOnTarget)
        {
            bestTourIdx = -1;
            bestInsertPos = -1;
            alreadyOnTarget = false;

            if (!ctx.StopIndex.TryGetValue(stop.StopEntity, out int si) || !ctx.HasEdge[si])
                return false;

            var shortlist = new List<InsertionCandidate>();
            var cachedLengths = new Dictionary<int, float>();

            for (int o = 0; o < ctx.Tours.Count; o++)
            {
                if (o == sourceTourIdx || dissolvedSet.Contains(o))
                    continue;
                var other = ctx.Tours[o];
                if (other.Count == 0 || other.Count >= absorptionMaxStops)
                    continue;

                // Do not dump external stops into station terminal lines or express hub shuttles
                if (IsHubConnectorExpressTour(ctx, other) || other[0].IsStationBay)
                    continue;

                // If the target line already visits this exact stop, no insertion is needed
                for (int i = 0; i < other.Count; i++)
                {
                    if (other[i].StopEntity == stop.StopEntity)
                    {
                        bestTourIdx = o;
                        bestInsertPos = i;
                        alreadyOnTarget = true;
                        return true;
                    }
                }

                int on = other.Count;
                float sizeBias = other.Count >= minAllowed ? 0f : 300f - math.min(250f, other.Count * 10f);
                for (int i = 0; i < on; i++)
                {
                    var a = other[i];
                    var b = other[(i + 1) % on];
                    float da = math.distance(a.Position, stop.Position);
                    float db = math.distance(b.Position, stop.Position);
                    if (math.min(da, db) > maxStraightRadius)
                        continue;

                    float straightDetour = math.max(0f, da + db - math.distance(a.Position, b.Position));
                    if (straightDetour > maxDetour)
                        continue;

                    shortlist.Add(new InsertionCandidate { Tour = o, Pos = i + 1, Cost = straightDetour + sizeBias });
                }
            }

            if (shortlist.Count == 0)
                return false;

            shortlist.Sort((x, y) => x.Cost.CompareTo(y.Cost));

            float bestScore = float.MaxValue;
            int look = math.min(shortlist.Count, shortlistCount);
            for (int k = 0; k < look; k++)
            {
                var cand = shortlist[k];
                var other = ctx.Tours[cand.Tour];
                int on = other.Count;
                var a = other[(cand.Pos - 1 + on) % on];
                var b = other[cand.Pos % on];

                if (!ctx.StopIndex.TryGetValue(a.StopEntity, out int ai) || !ctx.HasEdge[ai] ||
                    !ctx.StopIndex.TryGetValue(b.StopEntity, out int bi) || !ctx.HasEdge[bi])
                {
                    continue;
                }

                if (!TryCleanInsertionTriplet(ctx, other, cand.Pos, si, 4500f, out float toStop, out float fromStop))
                {
                    continue;
                }

                if (!TryLegLength(ctx, ai, bi, 5000f, out float direct))
                    direct = math.distance(a.Position, b.Position);

                float detour = math.max(0f, toStop + fromStop - direct);
                if (!cachedLengths.TryGetValue(cand.Tour, out float currentLen))
                {
                    currentLen = ComputeRealTourRoadLength(ctx, other, 5000f);
                    cachedLengths[cand.Tour] = currentLen;
                }

                if (detour > maxDetour || currentLen + detour > routeLengthLimit)
                    continue;

                float sizeBias = other.Count >= minAllowed ? 0f : 300f - math.min(250f, other.Count * 10f);
                float score = detour + sizeBias;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestTourIdx = cand.Tour;
                    bestInsertPos = cand.Pos;
                }
            }

            return bestTourIdx >= 0;
        }

        private static List<List<PlacedStop>> ClusterStopsByDistance(List<PlacedStop> stops, float maxClusterDist)
        {
            var result = new List<List<PlacedStop>>();
            var visited = new bool[stops.Count];

            for (int i = 0; i < stops.Count; i++)
            {
                if (visited[i])
                    continue;

                var cluster = new List<PlacedStop>();
                var queue = new Queue<int>();
                queue.Enqueue(i);
                visited[i] = true;

                while (queue.Count > 0)
                {
                    int curr = queue.Dequeue();
                    cluster.Add(stops[curr]);

                    float3 posCurr = stops[curr].Position;
                    for (int j = 0; j < stops.Count; j++)
                    {
                        if (!visited[j])
                        {
                            float d = math.distance(posCurr, stops[j].Position);
                            if (d <= maxClusterDist)
                            {
                                visited[j] = true;
                                queue.Enqueue(j);
                            }
                        }
                    }
                }

                result.Add(cluster);
            }

            return result;
        }

        private static List<PlacedStop> OrderStopsCircular(List<PlacedStop> stops)
        {
            if (stops.Count <= 3) return stops;

            float2 centroid = float2.zero;
            for (int i = 0; i < stops.Count; i++)
                centroid += stops[i].Position.xz;
            centroid /= stops.Count;

            var sorted = new List<PlacedStop>(stops);
            sorted.Sort((a, b) =>
            {
                float angleA = math.atan2(a.Position.z - centroid.y, a.Position.x - centroid.x);
                float angleB = math.atan2(b.Position.z - centroid.y, b.Position.x - centroid.x);
                return angleA.CompareTo(angleB);
            });
            return sorted;
        }

        // Dedicated pass for isolated clusters (e.g. settlements across bridges or rivers)
        private void PlanUnservedClusters(PlanContext ctx, int minStopFloor = -1)
        {
            var unservedStops = new List<PlacedStop>();
            for (int i = 0; i < ctx.Stops.Count; i++)
            {
                var stop = ctx.Stops[i];
                if (!stop.IsStationBay && !ctx.Served.Contains(stop.StopEntity) && ctx.HasEdge[i])
                {
                    unservedStops.Add(stop);
                }
            }

            if (unservedStops.Count < 3)
                return;

            int targetMin = minStopFloor >= 0 ? minStopFloor : ctx.MinStops;
            var clusters = ClusterStopsByDistance(unservedStops, 2000f);
            for (int cl = 0; cl < clusters.Count; cl++)
            {
                var cluster = clusters[cl];
                if (cluster.Count < 3)
                    continue;

                int minStops = math.min(cluster.Count, math.max(ABSOLUTE_MIN_STOPS, targetMin));
                int consecutiveFailures = 0;
                int maxConsecutiveClusterFailures = math.max(40, cluster.Count);

                for (int sIdx = 0; sIdx < cluster.Count; sIdx++)
                {
                    if (consecutiveFailures >= maxConsecutiveClusterFailures)
                        break;

                    var seed = cluster[sIdx];
                    if (ctx.Served.Contains(seed.StopEntity))
                        continue;

                    int seedGlobalIdx;
                    if (!ctx.StopIndex.TryGetValue(seed.StopEntity, out seedGlobalIdx) || !ctx.HasEdge[seedGlobalIdx])
                        continue;

                    var seedD = ctx.StopEdge[seedGlobalIdx];
                    float3 seedFromPos = ctx.StopFromPos[seedGlobalIdx];

                    var legs = new List<List<DirectedRoadEdge>>();
                    legs.Add(new List<DirectedRoadEdge> { seedD });
                    var legStopIds = new List<Entity> { seed.StopEntity };
                    var chainStops = new HashSet<Entity> { seed.StopEntity };

                    float length = seedD.Length;
                    Entity currNode = seedD.ToNode;
                    float3 currHeading = seedD.TangentAtTo;
                    var currEdge = seedD;

                    int maxChain = math.min(cluster.Count, ctx.MaxStops);

                    for (int step = 0; step < maxChain - 1; step++)
                    {
                        if (!SelectNextLoopChainStop(
                                ctx, currNode, currHeading, currEdge.EdgeEntity, seedFromPos, length,
                                3500f, chainStops,
                                out int bestGlobalIdx, out float bestCost, out List<DirectedRoadEdge> bestPath))
                        {
                            break;
                        }

                        var leg = new List<DirectedRoadEdge>(bestPath);
                        leg.Add(ctx.StopEdge[bestGlobalIdx]);
                        legs.Add(leg);
                        legStopIds.Add(ctx.Stops[bestGlobalIdx].StopEntity);
                        chainStops.Add(ctx.Stops[bestGlobalIdx].StopEntity);

                        length += bestCost + ctx.StopEdge[bestGlobalIdx].Length;
                        var lastEdge = leg[leg.Count - 1];
                        currNode = lastEdge.ToNode;
                        currHeading = lastEdge.TangentAtTo;
                        currEdge = lastEdge;
                    }

                    // Close the loop back to seed
                    float closingLimit = math.clamp(ctx.MaxRouteLength * 0.5f, 3000f, 10000f);
                    List<DirectedRoadEdge> acceptedCycle = null;
                    while (true)
                    {
                        var returnPath = FindShortestRoadPath(currNode, seedD.FromNode, currHeading, ctx.NodeOutEdges, ctx.NodePositions, closingLimit, false, seedD.TangentAtFrom, currEdge.EdgeEntity, seedD.EdgeEntity);
                        if (returnPath != null)
                        {
                            var cycle = new List<DirectedRoadEdge>();
                            for (int l = 0; l < legs.Count; l++)
                                cycle.AddRange(legs[l]);
                            cycle.AddRange(returnPath);

                            float len;
                            if (ValidateCycle(cycle, ctx.NodeOutEdges, out len, ctx.MaxRouteLength))
                            {
                                acceptedCycle = cycle;
                                break;
                            }
                        }

                        if (legs.Count <= 1)
                            break;

                        chainStops.Remove(legStopIds[legStopIds.Count - 1]);
                        legStopIds.RemoveAt(legStopIds.Count - 1);
                        legs.RemoveAt(legs.Count - 1);
                        var prevLeg = legs[legs.Count - 1];
                        currNode = prevLeg[prevLeg.Count - 1].ToNode;
                        currHeading = prevLeg[prevLeg.Count - 1].TangentAtTo;
                        currEdge = prevLeg[prevLeg.Count - 1];
                    }

                    bool accepted = false;
                    if (acceptedCycle != null)
                    {
                        var tour = BuildTourFromRoadCycle(acceptedCycle, ctx.EdgeForwardStops, ctx.EdgeBackwardStops, ctx.MaxStops);
                        if (tour.Count >= minStops)
                        {
                            AcceptTour(ctx, tour);
                            log.Info($"PlanUnservedClusters: Built Isolated Cluster Loop #{ctx.Tours.Count} with {tour.Count} stops.");
                            accepted = true;
                            consecutiveFailures = 0;
                        }
                    }

                    if (!accepted)
                    {
                        consecutiveFailures++;
                    }
                }
            }
        }

        // Drive length from stop A to stop B along the planner's road graph (stop positions on their edges
        // included). Returns false when no legal path exists within maxSearch.
        private bool TryLegLength(PlanContext ctx, int ai, int bi, float maxSearch, out float length)
        {
            length = 0f;
            if (!ctx.HasEdge[ai] || !ctx.HasEdge[bi])
                return false;

            var ea = ctx.StopEdge[ai];
            var eb = ctx.StopEdge[bi];

            if (ea.EdgeEntity == eb.EdgeEntity && ea.FromNode == eb.FromNode && ctx.AlongTravel[bi] >= ctx.AlongTravel[ai])
            {
                length = (ctx.AlongTravel[bi] - ctx.AlongTravel[ai]) * ea.Length;
                return true;
            }

            var path = FindShortestRoadPath(ea.ToNode, eb.FromNode, ea.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxSearch, false, eb.TangentAtFrom, ea.EdgeEntity, eb.EdgeEntity);
            if (path == null)
                return false;

            length = (1f - ctx.AlongTravel[ai]) * ea.Length + PathLength(path) + ctx.AlongTravel[bi] * eb.Length;
            return true;
        }

        // ------------------------------------------------------------------
        // Phase F: last-mile stops go where they add the least detour
        // ------------------------------------------------------------------

        private void AbsorbUnservedStopsIntoExistingTours(PlanContext ctx)
        {
            if (ctx.Tours.Count == 0)
                return;

            PlanDirectInsertions(ctx);
            // Only run a second chained pass if the first pass actually absorbed at least 1 stop.
            if (PlanLastMileInsertions(ctx) > 0)
            {
                PlanLastMileInsertions(ctx);
            }
        }

        private static bool IsHubConnectorExpressTour(PlanContext ctx, List<PlacedStop> tour)
        {
            return tour != null && ctx.HubConnectorTours.Contains(tour);
        }

        private void PadHubConnectorTourToMinStops(
            PlanContext ctx,
            List<HubAnchor> anchors,
            List<int> loopIndices,
            List<PlacedStop> tour,
            int minHubStops)
        {
            var excludeIds = new HashSet<Entity>();
            var roadProxyByStop = new Dictionary<Entity, int>();
            for (int i = 0; i < tour.Count; i++)
            {
                excludeIds.Add(tour[i].StopEntity);
            }
            for (int k = 0; k < loopIndices.Count; k++)
            {
                var anc = anchors[loopIndices[k]];
                int proxyIdx = anc.RoadProxyIdx;
                if (proxyIdx < 0 && ctx.StopIndex.TryGetValue(anc.Stop.StopEntity, out int si) && ctx.HasEdge[si])
                    proxyIdx = si;
                if (proxyIdx >= 0)
                    roadProxyByStop[anc.Stop.StopEntity] = proxyIdx;
            }

            while (tour.Count < minHubStops)
            {
                var legCands = new List<(int Pos, int CandIdx, int Ai, int Bi, float DirectRoad, float StraightDetour)>();

                for (int i = 0; i < tour.Count; i++)
                {
                    int next = (i + 1) % tour.Count;
                    var stA = tour[i];
                    var stB = tour[next];

                    if (!roadProxyByStop.TryGetValue(stA.StopEntity, out int ai) || !ctx.HasEdge[ai])
                    {
                        if (!ctx.StopIndex.TryGetValue(stA.StopEntity, out ai) || !ctx.HasEdge[ai])
                            continue;
                    }
                    if (!roadProxyByStop.TryGetValue(stB.StopEntity, out int bi) || !ctx.HasEdge[bi])
                    {
                        if (!ctx.StopIndex.TryGetValue(stB.StopEntity, out bi) || !ctx.HasEdge[bi])
                            continue;
                    }

                    float direct = math.distance(stA.Position, stB.Position);
                    float3 midPoint = (stA.Position + stB.Position) * 0.5f;
                    float searchRadius = math.max(1200f, direct * 0.6f);

                    for (int s = 0; s < ctx.Stops.Count; s++)
                    {
                        var cand = ctx.Stops[s];
                        if (cand.IsStationBay || !ctx.HasEdge[s] || excludeIds.Contains(cand.StopEntity))
                            continue;
                        if (math.distance(cand.Position, midPoint) > searchRadius)
                            continue;

                        float straightDetour = math.max(0f, math.distance(stA.Position, cand.Position) + math.distance(cand.Position, stB.Position) - direct);
                        if (straightDetour <= 2800f)
                        {
                            legCands.Add((i + 1, s, ai, bi, direct, straightDetour));
                        }
                    }
                }

                if (legCands.Count == 0)
                    break;

                legCands.Sort((x, y) => x.StraightDetour.CompareTo(y.StraightDetour));

                int bestPos = -1;
                int bestCandIdx = -1;
                float bestDetour = float.MaxValue;
                int checks = math.min(legCands.Count, 8);
                for (int k = 0; k < checks; k++)
                {
                    var item = legCands[k];
                    if (!TryCleanInsertionLeg(ctx, item.Ai, item.CandIdx, 8000f, out float toStop) ||
                        !TryCleanInsertionLeg(ctx, item.CandIdx, item.Bi, 8000f, out float fromStop))
                        continue;

                    if (!TryLegLength(ctx, item.Ai, item.Bi, 12000f, out float directRoad))
                        directRoad = item.DirectRoad;

                    float detour = math.max(0f, toStop + fromStop - directRoad);
                    if (detour < bestDetour && detour <= 3000f)
                    {
                        bestDetour = detour;
                        bestPos = item.Pos;
                        bestCandIdx = item.CandIdx;
                    }
                }

                if (bestCandIdx < 0)
                    break;

                var chosen = ctx.Stops[bestCandIdx];
                tour.Insert(bestPos, chosen);
                excludeIds.Add(chosen.StopEntity);
                roadProxyByStop[chosen.StopEntity] = bestCandIdx;
            }
        }

        private int PlanLastMileInsertions(PlanContext ctx)
        {
            int inserted = 0;
            for (int s = 0; s < ctx.Stops.Count; s++)
            {
                var stop = ctx.Stops[s];
                if (ctx.Served.Contains(stop.StopEntity) || !ctx.HasEdge[s])
                    continue;

                // 1. Shortlist insertion points by straight-line detour (cheap)
                var shortlist = new List<InsertionCandidate>();
                for (int ti = 0; ti < ctx.Tours.Count; ti++)
                {
                    var tour = ctx.Tours[ti];
                    if (tour.Count >= ctx.MaxStops + 4 || IsHubConnectorExpressTour(ctx, tour))
                        continue;

                    int n = tour.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var a = tour[i];
                        var b = tour[(i + 1) % n];
                        float da = math.distance(a.Position, stop.Position);
                        float db = math.distance(b.Position, stop.Position);
                        if (math.min(da, db) > 1800f)
                            continue;

                        shortlist.Add(new InsertionCandidate { Tour = ti, Pos = i + 1, Cost = da + db - math.distance(a.Position, b.Position) });
                    }
                }
                shortlist.Sort((x, y) => x.Cost.CompareTo(y.Cost));

                // 2. Re-rank the best few by the REAL drive: a stop may only join a line if the bus can legally
                //    get to it and on to the next stop (it can't if the stop sits in a one-way pocket).
                InsertionCandidate best = default(InsertionCandidate);
                float bestDetour = float.MaxValue;
                bool found = false;
                int look = math.min(shortlist.Count, LASTMILE_CANDIDATES);
                for (int k = 0; k < look; k++)
                {
                    var cand = shortlist[k];
                    var tour = ctx.Tours[cand.Tour];
                    int n = tour.Count;
                    int ai, bi;
                    if (!ctx.StopIndex.TryGetValue(tour[(cand.Pos - 1 + n) % n].StopEntity, out ai) ||
                        !ctx.StopIndex.TryGetValue(tour[cand.Pos % n].StopEntity, out bi))
                        continue;

                    float toStop, fromStop, direct;
                    if (!TryCleanInsertionTriplet(ctx, tour, cand.Pos, s, 4000f, out toStop, out fromStop))
                        continue;
                    if (!TryLegLength(ctx, ai, bi, 5000f, out direct))
                        direct = 0f;

                    float detour = toStop + fromStop - direct;
                    if (detour < bestDetour)
                    {
                        bestDetour = detour;
                        best = cand;
                        found = true;
                    }
                }

                if (found && bestDetour <= LASTMILE_MAX_DETOUR && (ComputeRealTourRoadLength(ctx, ctx.Tours[best.Tour], 5000f) + bestDetour <= ctx.MaxRouteLength * 1.35f))
                {
                    ctx.Tours[best.Tour].Insert(best.Pos, stop);
                    ctx.Served.Add(stop.StopEntity);
                    ctx.StopUseCount.TryGetValue(stop.StopEntity, out int prevUse);
                    ctx.StopUseCount[stop.StopEntity] = prevUse + 1;
                    inserted++;
                    log.Info($"Phase F: Integrated last-mile stop {stop.StopEntity.Index} into Line #{best.Tour + 1} (detour {bestDetour:F0}m)");
                }
                else
                {
                    log.Warn($"Phase F: stop {stop.StopEntity.Index} could not be joined to any line without an illegal or excessive detour; left unserved");
                }
            }
            return inserted;
        }

        // ------------------------------------------------------------------
        // Tour validation and unreachable leg pruning
        // ------------------------------------------------------------------

        private void ValidateAndPruneTours(PlanContext ctx)
        {
            for (int ti = ctx.Tours.Count - 1; ti >= 0; ti--)
            {
                var tour = ctx.Tours[ti];
                if (tour == null || tour.Count < ABSOLUTE_MIN_STOPS)
                {
                    DropTour(ctx, ti);
                    continue;
                }

                // Check legs and attempt to prune unreachable curbside stops
                float legLimit = GetValidationLegSearchLimit(ctx);
                bool modified = true;
                int maxIterations = tour.Count;
                while (modified && tour.Count >= ABSOLUTE_MIN_STOPS && maxIterations-- > 0)
                {
                    modified = false;
                    int n = tour.Count;
                    for (int i = 0; i < n; i++)
                    {
                        int nextIdx = (i + 1) % n;
                        var stA = tour[i];
                        var stB = tour[nextIdx];

                        // Skip station bays for road-graph leg length if they don't have edges
                        if (!ctx.StopIndex.TryGetValue(stA.StopEntity, out int ai) ||
                            !ctx.StopIndex.TryGetValue(stB.StopEntity, out int bi) ||
                            !ctx.HasEdge[ai] || !ctx.HasEdge[bi])
                        {
                            continue;
                        }

                        if (!TryLegLength(ctx, ai, bi, legLimit, out _))
                        {
                            // Unreachable leg from i to nextIdx!
                            // Try bypassing stB if stB is not a station bay and tour.Count > ABSOLUTE_MIN_STOPS
                            if (!stB.IsStationBay && tour.Count > ABSOLUTE_MIN_STOPS)
                            {
                                int nextNextIdx = (i + 2) % n;
                                var stC = tour[nextNextIdx];
                                bool canSkipB = false;
                                if (!ctx.StopIndex.TryGetValue(stC.StopEntity, out int ci) || !ctx.HasEdge[ci])
                                {
                                    canSkipB = true;
                                }
                                else if (TryLegLength(ctx, ai, ci, legLimit, out _))
                                {
                                    canSkipB = true;
                                }

                                if (canSkipB)
                                {
                                    log.Info($"ValidateAndPruneTours: Pruned unreachable stop {stB.StopEntity.Index} from tour #{ti + 1}.");
                                    tour.RemoveAt(nextIdx);
                                    UnserveStopIfOrphaned(ctx, stB.StopEntity, ti);
                                    modified = true;
                                    break;
                                }
                            }

                            // If stB cannot be bypassed, try bypassing stA if stA is not a station bay
                            int prevIdx = (i - 1 + n) % n;
                            var stPrev = tour[prevIdx];
                            if (!stA.IsStationBay && tour.Count > ABSOLUTE_MIN_STOPS)
                            {
                                bool canSkipA = false;
                                if (!ctx.StopIndex.TryGetValue(stPrev.StopEntity, out int pi) || !ctx.HasEdge[pi])
                                {
                                    canSkipA = true;
                                }
                                else if (TryLegLength(ctx, pi, bi, legLimit, out _))
                                {
                                    canSkipA = true;
                                }

                                if (canSkipA)
                                {
                                    log.Info($"ValidateAndPruneTours: Pruned unreachable stop {stA.StopEntity.Index} from tour #{ti + 1}.");
                                    tour.RemoveAt(i);
                                    UnserveStopIfOrphaned(ctx, stA.StopEntity, ti);
                                    modified = true;
                                    break;
                                }
                            }

                            break;
                        }
                    }
                }

                // Final verification: ensure tour has no remaining broken legs and does not exceed max length
                int finalN = tour.Count;
                if (finalN < ABSOLUTE_MIN_STOPS)
                {
                    log.Warn($"ValidateAndPruneTours: Dropping tour #{ti + 1} because it has fewer than {ABSOLUTE_MIN_STOPS} stops after pruning.");
                    DropTour(ctx, ti);
                    continue;
                }

                bool hasBadLeg = false;
                float tourLen = 0f;
                for (int i = 0; i < finalN; i++)
                {
                    var stA = tour[i];
                    var stB = tour[(i + 1) % finalN];
                    if (ctx.StopIndex.TryGetValue(stA.StopEntity, out int ai) &&
                        ctx.StopIndex.TryGetValue(stB.StopEntity, out int bi) &&
                        ctx.HasEdge[ai] && ctx.HasEdge[bi])
                    {
                        if (!TryLegLength(ctx, ai, bi, legLimit, out float leg))
                        {
                            hasBadLeg = true;
                            break;
                        }
                        tourLen += leg;
                    }
                }

                if (hasBadLeg)
                {
                    log.Warn($"ValidateAndPruneTours: Dropping tour #{ti + 1} because it contains unreachable legs (len={tourLen:F0}m, stops={tour.Count}).");
                    DropTour(ctx, ti);
                    continue;
                }

                // Trim excess-length valid tours iteratively from their highest-detour non-station stops instead of deleting the whole line.
                float maxAllowedTourLen = ctx.MaxRouteLength * 1.5f;
                int minTrimFloor = math.max(ABSOLUTE_MIN_STOPS, math.min(ctx.MinStops, 6));
                while (tourLen > maxAllowedTourLen && tour.Count > minTrimFloor)
                {
                    int n = tour.Count;
                    int bestDropIdx = -1;
                    float bestSaving = float.MinValue;
                    for (int i = 0; i < n; i++)
                    {
                        if (tour[i].IsStationBay)
                            continue;
                        int prevIdx = (i - 1 + n) % n;
                        int nextIdx = (i + 1) % n;
                        if (!ctx.StopIndex.TryGetValue(tour[prevIdx].StopEntity, out int pi) || !ctx.HasEdge[pi] ||
                            !ctx.StopIndex.TryGetValue(tour[i].StopEntity, out int ci) || !ctx.HasEdge[ci] ||
                            !ctx.StopIndex.TryGetValue(tour[nextIdx].StopEntity, out int ni) || !ctx.HasEdge[ni])
                        {
                            continue;
                        }

                        if (!TryLegLength(ctx, pi, ni, legLimit, out float direct))
                            continue;
                        if (!TryLegLength(ctx, pi, ci, legLimit, out float l1)) l1 = 0f;
                        if (!TryLegLength(ctx, ci, ni, legLimit, out float l2)) l2 = 0f;
                        float saving = (l1 + l2) - direct;
                        if (saving > bestSaving)
                        {
                            bestSaving = saving;
                            bestDropIdx = i;
                        }
                    }

                    if (bestDropIdx < 0 || bestSaving <= 1f)
                        break;

                    var dropped = tour[bestDropIdx];
                    tour.RemoveAt(bestDropIdx);
                    UnserveStopIfOrphaned(ctx, dropped.StopEntity, ti);
                    tourLen = ComputeRealTourRoadLength(ctx, tour, legLimit);
                }

                if (tourLen > maxAllowedTourLen)
                {
                    log.Warn($"ValidateAndPruneTours: Dropping tour #{ti + 1} because it still exceeds maximum length after trimming (len={tourLen:F0}m).");
                    DropTour(ctx, ti);
                }
            }
        }

        private float ComputeRealTourRoadLength(PlanContext ctx, List<PlacedStop> tour, float legLimit)
        {
            if (tour == null || tour.Count < 2)
                return 0f;
            float total = 0f;
            int n = tour.Count;
            for (int i = 0; i < n; i++)
            {
                var stA = tour[i];
                var stB = tour[(i + 1) % n];
                if (ctx.StopIndex.TryGetValue(stA.StopEntity, out int ai) &&
                    ctx.StopIndex.TryGetValue(stB.StopEntity, out int bi) &&
                    ctx.HasEdge[ai] && ctx.HasEdge[bi] &&
                    TryLegLength(ctx, ai, bi, legLimit, out float leg))
                {
                    total += leg;
                }
                else
                {
                    total += math.distance(stA.Position, stB.Position) * 1.25f;
                }
            }
            return total;
        }

        private bool SelectNextLoopChainStop(
            PlanContext ctx,
            Entity currNode,
            float3 currHeading,
            Entity currEdgeEntity,
            float3 seedFromPos,
            float currentLength,
            float maxStraightRange,
            HashSet<Entity> chainStops,
            out int bestStopIdx,
            out float bestLegCost,
            out List<DirectedRoadEdge> bestPath)
        {
            bestStopIdx = -1;
            bestLegCost = 0f;
            bestPath = null;

            if (!ctx.NodePositions.TryGetValue(currNode, out float3 curPos))
                return false;

            // Rank candidates preferring unserved stops first, while allowing shared stops (up to 3 lines)
            // when needed to bridge loops or avoid leaving unserved pockets.
            var cands = new List<StopCandidate>();
            var stops = ctx.Stops;
            for (int c = 0; c < stops.Count; c++)
            {
                if (!ctx.HasEdge[c])
                    continue;
                var cs = stops[c];
                if (cs.IsStationBay || chainStops.Contains(cs.StopEntity))
                    continue;

                ctx.StopUseCount.TryGetValue(cs.StopEntity, out int useCount);
                if (useCount >= 3)
                    continue;

                float lb = math.distance(curPos, ctx.StopFromPos[c]);
                if (lb > maxStraightRange)
                    continue;

                cands.Add(new StopCandidate { Bound = lb, Index = c });
            }

            if (cands.Count == 0)
                return false;

            cands.Sort((a, b) => a.Bound.CompareTo(b.Bound));

            float bestScore = float.MaxValue;
            for (int k = 0; k < cands.Count; k++)
            {
                if (cands[k].Bound >= bestScore)
                    break;

                int c = cands[k].Index;
                var cd = ctx.StopEdge[c];
                float homeLb = ctx.NodePositions.TryGetValue(cd.ToNode, out float3 toPos) ? math.distance(toPos, seedFromPos) : 0f;
                if (currentLength + cands[k].Bound + cd.Length + homeLb > ctx.MaxRouteLength)
                    continue;

                var path = FindShortestRoadPath(currNode, cd.FromNode, currHeading, ctx.NodeOutEdges, ctx.NodePositions, 4000f, false, cd.TangentAtFrom, currEdgeEntity, cd.EdgeEntity);
                if (path == null)
                    continue;

                if (currEdgeEntity != Entity.Null)
                {
                    if ((path.Count == 0 && cd.EdgeEntity == currEdgeEntity) ||
                        (path.Count > 0 && (path[0].EdgeEntity == currEdgeEntity || (path.Count > 1 && path[1].EdgeEntity == currEdgeEntity))))
                    {
                        continue;
                    }
                }

                // Reject within-leg out-and-back median/overpass U-turn spurs
                bool selfReversal = false;
                int checkTotal = path.Count + 1;
                for (int i = 0; i < checkTotal && !selfReversal; i++)
                {
                    var e1 = i < path.Count ? path[i] : cd;
                    if (currEdgeEntity != Entity.Null && i < 6 && e1.EdgeEntity == currEdgeEntity && e1.ToNode == currNode)
                    {
                        selfReversal = true;
                        break;
                    }
                    int jMax = math.min(checkTotal, i + 9);
                    for (int j = i + 1; j < jMax; j++)
                    {
                        var e2 = j < path.Count ? path[j] : cd;
                        if (e1.EdgeEntity == e2.EdgeEntity && e1.FromNode != e2.FromNode)
                        {
                            selfReversal = true;
                            break;
                        }
                    }
                }
                if (selfReversal)
                    continue;

                float pathLen = PathLength(path);
                var st = stops[c];
                ctx.StopUseCount.TryGetValue(st.StopEntity, out int useCount);
                int fromIdx = ctx.StopEdge.Length > 0 && currEdgeEntity != Entity.Null ? FindStopIdxForDirectedEdge(ctx, currEdgeEntity, currNode) : -1;
                if (fromIdx >= 0 && IsImmediateStopReversal(ctx, fromIdx, c))
                    continue;
                float uTurnPenalty = (fromIdx >= 0) ? GetStopLegReversalPenalty(ctx, fromIdx, c, pathLen) : 0f;
                float score = pathLen + uTurnPenalty + (ctx.Served.Contains(st.StopEntity) ? 900f + useCount * 350f : 0f);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestLegCost = pathLen;
                    bestStopIdx = c;
                    bestPath = path;
                }
            }

            return bestStopIdx >= 0;
        }

        private void UnserveStopIfOrphaned(PlanContext ctx, Entity stopEntity, int skipTourIdx)
        {
            int count = 0;
            for (int t = 0; t < ctx.Tours.Count; t++)
            {
                if (t == skipTourIdx) continue;
                var tour = ctx.Tours[t];
                for (int s = 0; s < tour.Count; s++)
                {
                    if (tour[s].StopEntity == stopEntity)
                        count++;
                }
            }

            if (count > 0)
            {
                ctx.StopUseCount[stopEntity] = count;
                return;
            }

            ctx.StopUseCount.Remove(stopEntity);
            ctx.Served.Remove(stopEntity);
        }

        private static bool IsImmediateStopReversal(PlanContext ctx, int fromStopIdx, int toStopIdx)
        {
            if (fromStopIdx < 0 || toStopIdx < 0 ||
                fromStopIdx >= ctx.HasEdge.Length || toStopIdx >= ctx.HasEdge.Length ||
                !ctx.HasEdge[fromStopIdx] || !ctx.HasEdge[toStopIdx])
            {
                return false;
            }

            var ea = ctx.StopEdge[fromStopIdx];
            var eb = ctx.StopEdge[toStopIdx];
            if (ea.EdgeEntity == eb.EdgeEntity && ea.FromNode != eb.FromNode)
                return true;

            return ea.ToNode == eb.FromNode && IsHairpin(ea.TangentAtTo, eb.TangentAtFrom);
        }

        private static float GetStopLegReversalPenalty(PlanContext ctx, int fromStopIdx, int toStopIdx, float legDist)
        {
            if (fromStopIdx < 0 || toStopIdx < 0 ||
                fromStopIdx >= ctx.HasEdge.Length || toStopIdx >= ctx.HasEdge.Length ||
                !ctx.HasEdge[fromStopIdx] || !ctx.HasEdge[toStopIdx])
            {
                return 0f;
            }

            var ea = ctx.StopEdge[fromStopIdx];
            var eb = ctx.StopEdge[toStopIdx];
            if (ea.EdgeEntity == eb.EdgeEntity && ea.FromNode != eb.FromNode)
                return 3000f;
            if (ea.ToNode == eb.FromNode && IsHairpin(ea.TangentAtTo, eb.TangentAtFrom))
                return 3500f;
            if (legDist < 450f && math.dot(ea.TangentAtTo, eb.TangentAtFrom) < -0.70f)
                return 900f;
            return 0f;
        }

        private int FindStopIdxForDirectedEdge(PlanContext ctx, Entity edgeEntity, Entity toNode)
        {
            for (int i = 0; i < ctx.HasEdge.Length; i++)
            {
                if (ctx.HasEdge[i] && ctx.StopEdge[i].EdgeEntity == edgeEntity && ctx.StopEdge[i].ToNode == toNode)
                    return i;
            }
            return -1;
        }

        private bool TryCleanInsertionLeg(PlanContext ctx, int ai, int bi, float maxSearch, out float dist)
        {
            if (!TryLegLength(ctx, ai, bi, maxSearch, out dist))
                return false;
            return !IsImmediateStopReversal(ctx, ai, bi);
        }

        private bool TryLegWithEdges(
            PlanContext ctx,
            int ai,
            int bi,
            float maxSearch,
            out float length,
            out List<DirectedRoadEdge> fullEdges)
        {
            length = 0f;
            fullEdges = null;
            if (!ctx.HasEdge[ai] || !ctx.HasEdge[bi])
                return false;

            var ea = ctx.StopEdge[ai];
            var eb = ctx.StopEdge[bi];

            if (ea.EdgeEntity == eb.EdgeEntity && ea.FromNode == eb.FromNode && ctx.AlongTravel[bi] >= ctx.AlongTravel[ai])
            {
                length = (ctx.AlongTravel[bi] - ctx.AlongTravel[ai]) * ea.Length;
                fullEdges = new List<DirectedRoadEdge>(1) { ea };
                return true;
            }

            var path = FindShortestRoadPath(ea.ToNode, eb.FromNode, ea.TangentAtTo, ctx.NodeOutEdges, ctx.NodePositions, maxSearch, false, eb.TangentAtFrom, ea.EdgeEntity, eb.EdgeEntity);
            if (path == null)
                return false;

            length = (1f - ctx.AlongTravel[ai]) * ea.Length + PathLength(path) + ctx.AlongTravel[bi] * eb.Length;
            fullEdges = new List<DirectedRoadEdge>(path.Count + 2);
            fullEdges.Add(ea);
            fullEdges.AddRange(path);
            fullEdges.Add(eb);
            return true;
        }

        private static bool HasSelfOutAndBackReversal(List<DirectedRoadEdge> legEdges, int window = 8)
        {
            if (legEdges == null || legEdges.Count < 2)
                return false;

            for (int i = 0; i < legEdges.Count; i++)
            {
                var e1 = legEdges[i];
                int maxJ = math.min(legEdges.Count, i + 1 + window);
                for (int j = i + 1; j < maxJ; j++)
                {
                    var e2 = legEdges[j];
                    if (e1.EdgeEntity == e2.EdgeEntity && e1.FromNode != e2.FromNode)
                        return true;
                }
            }

            return false;
        }

        private static bool HasOutAndBackEdgeReversal(List<DirectedRoadEdge> leg1, List<DirectedRoadEdge> leg2)
        {
            if (leg1 == null || leg2 == null || leg1.Count == 0 || leg2.Count == 0)
                return false;

            int k1 = math.min(3, leg1.Count);
            int k2 = math.min(3, leg2.Count);
            int start1 = leg1.Count - k1;

            for (int i = start1; i < leg1.Count; i++)
            {
                var e1 = leg1[i];
                for (int j = 0; j < k2; j++)
                {
                    var e2 = leg2[j];
                    if (e1.EdgeEntity == e2.EdgeEntity && e1.FromNode != e2.FromNode)
                        return true;
                }
            }

            return false;
        }

        private bool TryCleanInsertionTriplet(
            PlanContext ctx,
            List<PlacedStop> tour,
            int insertPos,
            int si,
            float maxSearch,
            out float toStop,
            out float fromStop)
        {
            toStop = 0f;
            fromStop = 0f;
            int n = tour.Count;
            if (n < 2)
                return false;

            int aPos = (insertPos - 1 + n) % n;
            int bPos = insertPos % n;
            if (!ctx.StopIndex.TryGetValue(tour[aPos].StopEntity, out int ai) || !ctx.HasEdge[ai] ||
                !ctx.StopIndex.TryGetValue(tour[bPos].StopEntity, out int bi) || !ctx.HasEdge[bi])
            {
                return false;
            }

            if (IsImmediateStopReversal(ctx, ai, si) || IsImmediateStopReversal(ctx, si, bi))
                return false;

            if (!TryLegWithEdges(ctx, ai, si, maxSearch, out toStop, out var legTo) ||
                !TryLegWithEdges(ctx, si, bi, maxSearch, out fromStop, out var legFrom))
            {
                return false;
            }

            if (HasSelfOutAndBackReversal(legTo) || HasSelfOutAndBackReversal(legFrom) || HasOutAndBackEdgeReversal(legTo, legFrom))
                return false;

            if (n >= 3)
            {
                int prevPos = (aPos - 1 + n) % n;
                if (ctx.StopIndex.TryGetValue(tour[prevPos].StopEntity, out int prevIdx) &&
                    ctx.HasEdge[prevIdx] && prevIdx != ai && prevIdx != si &&
                    TryLegWithEdges(ctx, prevIdx, ai, maxSearch, out _, out var prevLeg) &&
                    HasOutAndBackEdgeReversal(prevLeg, legTo))
                {
                    return false;
                }

                int nextPos = (bPos + 1) % n;
                if (ctx.StopIndex.TryGetValue(tour[nextPos].StopEntity, out int nextIdx) &&
                    ctx.HasEdge[nextIdx] && nextIdx != bi && nextIdx != si &&
                    TryLegWithEdges(ctx, bi, nextIdx, maxSearch, out _, out var nextLeg) &&
                    HasOutAndBackEdgeReversal(legFrom, nextLeg))
                {
                    return false;
                }
            }

            return true;
        }

        private void DropTour(PlanContext ctx, int tourIdx)
        {
            var tour = ctx.Tours[tourIdx];
            ctx.Tours.RemoveAt(tourIdx);
            for (int s = 0; s < tour.Count; s++)
            {
                UnserveStopIfOrphaned(ctx, tour[s].StopEntity, -1);
            }
        }

        // ------------------------------------------------------------------
        // Diagnostics: check every leg with the same graph and report problems in the log
        // ------------------------------------------------------------------

        private void DiagnoseTours(PlanContext ctx)
        {
            int legsChecked = 0, unreachableLegs = 0, problemTours = 0;
            float longestTour = 0f;
            float totalLength = 0f;
            float legLimit = GetValidationLegSearchLimit(ctx);

            for (int ti = 0; ti < ctx.Tours.Count; ti++)
            {
                var tour = ctx.Tours[ti];
                int n = tour.Count;
                if (n < 2)
                    continue;

                float tourLen = 0f;
                int badLegs = 0;
                for (int i = 0; i < n; i++)
                {
                    int ai, bi;
                    if (!ctx.StopIndex.TryGetValue(tour[i].StopEntity, out ai) || !ctx.StopIndex.TryGetValue(tour[(i + 1) % n].StopEntity, out bi))
                        continue;
                    if (!ctx.HasEdge[ai] || !ctx.HasEdge[bi])
                        continue;

                    legsChecked++;
                    float leg;
                    if (!TryLegLength(ctx, ai, bi, legLimit, out leg))
                    {
                        badLegs++;
                        unreachableLegs++;
                        continue;
                    }
                    tourLen += leg;
                }

                totalLength += tourLen;
                longestTour = math.max(longestTour, tourLen);

                if (badLegs > 0 || tourLen > ctx.MaxRouteLength)
                {
                    problemTours++;
                    log.Warn($"Planner check: Line #{ti + 1} has {n} stops, est. {tourLen / 1000f:F1} km, {badLegs} leg(s) with no legal path in the planner's road graph");
                }
            }

            log.Info($"Planner check: {ctx.Tours.Count} lines, {legsChecked} legs checked, {unreachableLegs} without a legal path, {problemTours} problem lines, longest line {longestTour / 1000f:F1} km, total {totalLength / 1000f:F0} km");
        }
    }
}
