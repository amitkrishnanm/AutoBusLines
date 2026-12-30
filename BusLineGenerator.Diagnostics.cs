using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace AutoBusLines
{
    public partial class BusLineGenerator
    {
        public NetworkHealthSummary LatestDiagnostics { get; private set; } = new NetworkHealthSummary();

        private class DiagRoadEdge
        {
            public int Index;
            public Entity Entity;
            public Entity StartNode;
            public Entity EndNode;
            public float3 StartPos;
            public float3 EndPos;
            public float3 MidPos;
            public float Length;
            public bool IsOneWay;
            public bool ForwardFlow;
            public bool IsMunicipal;
            public int IslandId = -1;
        }

        private class DiagRoadIsland
        {
            public int IslandId;
            public List<DiagRoadEdge> Edges = new List<DiagRoadEdge>();
            public int MunicipalEdgeCount;
            public float MunicipalLengthMeters;
            public DiagRoadEdge RepresentativeMunicipalEdge;
            public int DepotCount;
            public int StationCount;
        }

        public NetworkHealthSummary EvaluateRoadNetworkHealth()
        {
            _roadScanner ??= World.GetOrCreateSystemManaged<RoadNetworkScanner>();
            _depotFinder ??= World.GetOrCreateSystemManaged<DepotFinderSystem>();
            _nameSystem ??= World.GetOrCreateSystemManaged<Game.UI.NameSystem>();

            _roadScanner.ScanNow();
            _depotFinder.ScanNow();

            var summary = new NetworkHealthSummary
            {
                BusDepotCount = _depotFinder.BusDepots.IsCreated ? _depotFinder.BusDepots.Length : 0,
                BusStationCount = _depotFinder.BusStations.IsCreated ? _depotFinder.BusStations.Length : 0
            };

            var municipalSet = new HashSet<Entity>();
            if (_roadScanner.RoadSegments.IsCreated)
            {
                for (int i = 0; i < _roadScanner.RoadSegments.Length; i++)
                    municipalSet.Add(_roadScanner.RoadSegments[i]);
            }

            var drivable = _roadScanner.DrivableSegments;
            int drivableCount = drivable.IsCreated ? drivable.Length : 0;

            var edgeRecords = new List<DiagRoadEdge>(drivableCount);
            var edgeIndexByEntity = new Dictionary<Entity, int>(drivableCount);
            var nodeToEdges = new Dictionary<Entity, List<int>>(drivableCount);

            for (int i = 0; i < drivableCount; i++)
            {
                Entity roadEnt = drivable[i];
                if (!EntityManager.Exists(roadEnt) ||
                    !EntityManager.HasComponent<Edge>(roadEnt) ||
                    !EntityManager.HasComponent<Curve>(roadEnt))
                {
                    continue;
                }

                var edge = EntityManager.GetComponentData<Edge>(roadEnt);
                if (edge.m_Start == Entity.Null || edge.m_End == Entity.Null)
                    continue;

                var curve = EntityManager.GetComponentData<Curve>(roadEnt);
                float len = MathUtils.Length(curve.m_Bezier);
                if (len < 0.1f)
                    continue;

                bool isOneWay = IsOneWayRoad(roadEnt, out bool forwardFlow);
                bool isMunicipal = municipalSet.Contains(roadEnt);

                int idx = edgeRecords.Count;
                var rec = new DiagRoadEdge
                {
                    Index = idx,
                    Entity = roadEnt,
                    StartNode = edge.m_Start,
                    EndNode = edge.m_End,
                    StartPos = MathUtils.Position(curve.m_Bezier, 0f),
                    EndPos = MathUtils.Position(curve.m_Bezier, 1f),
                    MidPos = MathUtils.Position(curve.m_Bezier, 0.5f),
                    Length = len,
                    IsOneWay = isOneWay,
                    ForwardFlow = forwardFlow,
                    IsMunicipal = isMunicipal
                };

                edgeRecords.Add(rec);
                edgeIndexByEntity[roadEnt] = idx;

                if (!nodeToEdges.TryGetValue(edge.m_Start, out var startList))
                {
                    startList = new List<int>(4);
                    nodeToEdges[edge.m_Start] = startList;
                }
                startList.Add(idx);

                if (edge.m_End != edge.m_Start)
                {
                    if (!nodeToEdges.TryGetValue(edge.m_End, out var endList))
                    {
                        endList = new List<int>(4);
                        nodeToEdges[edge.m_End] = endList;
                    }
                    endList.Add(idx);
                }

                if (isMunicipal)
                    summary.RoadEdgeCount++;
            }

            summary.DrivableEdgeCount = edgeRecords.Count;

            // 1. Compute undirected connected road islands
            var islands = new List<DiagRoadIsland>();
            bool[] visited = new bool[edgeRecords.Count];
            var queue = new Queue<int>();

            for (int startIdx = 0; startIdx < edgeRecords.Count; startIdx++)
            {
                if (visited[startIdx])
                    continue;

                int islandId = islands.Count;
                var island = new DiagRoadIsland { IslandId = islandId };
                islands.Add(island);

                visited[startIdx] = true;
                queue.Enqueue(startIdx);

                while (queue.Count > 0)
                {
                    int idx = queue.Dequeue();
                    var rec = edgeRecords[idx];
                    rec.IslandId = islandId;
                    island.Edges.Add(rec);

                    if (rec.IsMunicipal)
                    {
                        island.MunicipalEdgeCount++;
                        island.MunicipalLengthMeters += rec.Length;
                        island.RepresentativeMunicipalEdge ??= rec;
                    }

                    EnqueueNodeNeighbors(rec.StartNode, nodeToEdges, visited, queue);
                    EnqueueNodeNeighbors(rec.EndNode, nodeToEdges, visited, queue);
                }
            }

            // 2. Map Bus Depots and Bus Stations to their connected road islands & seed edges
            var depotSeedEdges = new HashSet<int>();
            if (_depotFinder.BusDepots.IsCreated)
            {
                for (int d = 0; d < _depotFinder.BusDepots.Length; d++)
                {
                    Entity depotEnt = _depotFinder.BusDepots[d];
                    int seedIdx = FindBuildingRoadSeedEdge(depotEnt, edgeRecords, edgeIndexByEntity, nodeToEdges);
                    if (seedIdx >= 0)
                    {
                        depotSeedEdges.Add(seedIdx);
                        int islandId = edgeRecords[seedIdx].IslandId;
                        if (islandId >= 0 && islandId < islands.Count)
                            islands[islandId].DepotCount++;
                    }
                }
            }

            if (_depotFinder.BusStations.IsCreated)
            {
                for (int s = 0; s < _depotFinder.BusStations.Length; s++)
                {
                    Entity stEnt = _depotFinder.BusStations[s];
                    int seedIdx = FindBuildingRoadSeedEdge(stEnt, edgeRecords, edgeIndexByEntity, nodeToEdges);
                    if (seedIdx >= 0)
                    {
                        int islandId = edgeRecords[seedIdx].IslandId;
                        if (islandId >= 0 && islandId < islands.Count)
                            islands[islandId].StationCount++;
                    }
                }
            }

            // 3. Report Disconnected Road Islands (municipal road islands without a reachable Bus Depot)
            int disconnectedDisplayNum = 0;
            for (int i = 0; i < islands.Count; i++)
            {
                var island = islands[i];
                if (island.MunicipalEdgeCount == 0)
                    continue;

                summary.IslandCount++;
                if (island.DepotCount > 0)
                {
                    summary.ReachableIslandCount++;
                }
                else
                {
                    summary.DisconnectedIslandCount++;
                    disconnectedDisplayNum++;
                    var rep = island.RepresentativeMunicipalEdge ?? island.Edges[0];
                    float km = math.max(0.01f, island.MunicipalLengthMeters / 1000f);

                    summary.Diagnostics.Add(new NetworkDiagnosticItem
                    {
                        Kind = "DisconnectedIsland",
                        EdgeEntityIndex = rep.Entity.Index,
                        X = rep.MidPos.x,
                        Y = rep.MidPos.y,
                        Z = rep.MidPos.z,
                        LengthMeters = island.MunicipalLengthMeters,
                        Title = ModLocalization.Status("DiagIslandTitle", "Disconnected Road Area #{0}", disconnectedDisplayNum),
                        Detail = island.MunicipalEdgeCount == 1
                            ? ModLocalization.Status("DiagIslandDetailSingle", "1 road segment ({0} km) has no reachable Bus Depot.", km.ToString("0.00"))
                            : ModLocalization.Status("DiagIslandDetail", "{0} road segments ({1} km) have no reachable Bus Depot.", island.MunicipalEdgeCount, km.ToString("0.00"))
                    });
                }
            }

            // 4. Directed forward & backward BFS from Bus Depots to detect municipal one-way traps / unreachable branches
            if (depotSeedEdges.Count > 0 && edgeRecords.Count > 0)
            {
                var nodeOutgoingEdges = new Dictionary<Entity, List<int>>(nodeToEdges.Count);
                var nodeIncomingEdges = new Dictionary<Entity, List<int>>(nodeToEdges.Count);

                for (int i = 0; i < edgeRecords.Count; i++)
                {
                    var rec = edgeRecords[i];
                    if (!rec.IsOneWay || rec.ForwardFlow)
                    {
                        AddEdgeToNodeMap(nodeOutgoingEdges, rec.StartNode, i);
                        AddEdgeToNodeMap(nodeIncomingEdges, rec.EndNode, i);
                    }
                    if (!rec.IsOneWay || !rec.ForwardFlow)
                    {
                        AddEdgeToNodeMap(nodeOutgoingEdges, rec.EndNode, i);
                        AddEdgeToNodeMap(nodeIncomingEdges, rec.StartNode, i);
                    }
                }

                bool[] fwdReachable = new bool[edgeRecords.Count];
                bool[] bwdReachable = new bool[edgeRecords.Count];
                var fwdQ = new Queue<int>();
                var bwdQ = new Queue<int>();

                foreach (int seedIdx in depotSeedEdges)
                {
                    fwdReachable[seedIdx] = true;
                    bwdReachable[seedIdx] = true;
                    fwdQ.Enqueue(seedIdx);
                    bwdQ.Enqueue(seedIdx);
                }

                while (fwdQ.Count > 0)
                {
                    int curIdx = fwdQ.Dequeue();
                    var rec = edgeRecords[curIdx];
                    if (!rec.IsOneWay || rec.ForwardFlow)
                        EnqueueDirectedNeighbors(rec.EndNode, nodeOutgoingEdges, fwdReachable, fwdQ);
                    if (!rec.IsOneWay || !rec.ForwardFlow)
                        EnqueueDirectedNeighbors(rec.StartNode, nodeOutgoingEdges, fwdReachable, fwdQ);
                }

                while (bwdQ.Count > 0)
                {
                    int curIdx = bwdQ.Dequeue();
                    var rec = edgeRecords[curIdx];
                    if (!rec.IsOneWay || rec.ForwardFlow)
                        EnqueueDirectedNeighbors(rec.StartNode, nodeIncomingEdges, bwdReachable, bwdQ);
                    if (!rec.IsOneWay || !rec.ForwardFlow)
                        EnqueueDirectedNeighbors(rec.EndNode, nodeIncomingEdges, bwdReachable, bwdQ);
                }

                var trapVisited = new HashSet<int>();
                for (int i = 0; i < edgeRecords.Count; i++)
                {
                    var rec = edgeRecords[i];
                    if (!rec.IsMunicipal || rec.IslandId < 0 || islands[rec.IslandId].DepotCount == 0)
                        continue;

                    if (fwdReachable[i] && bwdReachable[i])
                        continue;

                    if (!trapVisited.Add(i))
                        continue;

                    // Group contiguous non-round-trip municipal edges into one diagnostic marker
                    var branch = new List<DiagRoadEdge>();
                    var bq = new Queue<DiagRoadEdge>();
                    bq.Enqueue(rec);
                    float branchLen = 0f;

                    while (bq.Count > 0)
                    {
                        var cur = bq.Dequeue();
                        branch.Add(cur);
                        branchLen += cur.Length;

                        CollectTrapNeighbors(cur.StartNode, nodeToEdges, edgeRecords, islands, fwdReachable, bwdReachable, trapVisited, bq);
                        CollectTrapNeighbors(cur.EndNode, nodeToEdges, edgeRecords, islands, fwdReachable, bwdReachable, trapVisited, bq);
                    }

                    if (branchLen < 12f)
                        continue;

                    DiagRoadEdge tipEdge = branch[0];
                    float3 tipPos = tipEdge.MidPos;
                    for (int b = 0; b < branch.Count; b++)
                    {
                        var be = branch[b];
                        if (nodeToEdges.TryGetValue(be.EndNode, out var eList) && eList.Count <= 1)
                        {
                            tipEdge = be;
                            tipPos = be.EndPos;
                            break;
                        }
                        if (nodeToEdges.TryGetValue(be.StartNode, out var sList) && sList.Count <= 1)
                        {
                            tipEdge = be;
                            tipPos = be.StartPos;
                            break;
                        }
                    }

                    int noFwd = 0, noBwd = 0;
                    var trapIdxSet = new HashSet<int>();
                    for (int b = 0; b < branch.Count; b++)
                    {
                        int bIdx = branch[b].Index;
                        trapIdxSet.Add(bIdx);
                        if (!fwdReachable[bIdx]) noFwd++;
                        if (!bwdReachable[bIdx]) noBwd++;
                    }
                    var gateList = new List<string>();
                    var seenGateEdges = new HashSet<int>();
                    for (int b = 0; b < branch.Count && gateList.Count < 5; b++)
                    {
                        var be = branch[b];
                        for (int side = 0; side < 2 && gateList.Count < 5; side++)
                        {
                            Entity bNode = side == 0 ? be.StartNode : be.EndNode;
                            if (bNode == Entity.Null || !nodeToEdges.TryGetValue(bNode, out var nEdges))
                                continue;
                            for (int ni = 0; ni < nEdges.Count && gateList.Count < 5; ni++)
                            {
                                int gIdx = nEdges[ni];
                                if (trapIdxSet.Contains(gIdx) || !seenGateEdges.Add(gIdx))
                                    continue;
                                var ge = edgeRecords[gIdx];
                                string gPrefab = SafePrefabName(_prefabSystem, ge.Entity);
                                gateList.Add($"{ge.Entity.Index}({gPrefab},1way={ge.IsOneWay},fwdFlow={ge.ForwardFlow},okF={fwdReachable[gIdx]},okB={bwdReachable[gIdx]},@({ge.MidPos.x:F0},{ge.MidPos.z:F0}))");
                            }
                        }
                    }
                    string tipRoadName = _nameSystem?.GetRenderedLabelName(tipEdge.Entity) ?? tipEdge.Entity.ToString();
                    string tipPrefab = SafePrefabName(_prefabSystem, tipEdge.Entity);
                    log.Info($"[Diagnostics] OneWayTrap #{summary.OneWayTrapCount + 1}: len={branchLen:F0}m, edges={branch.Count} (noFwd={noFwd}, noBwd={noBwd}), tip='{tipRoadName}' ({tipPrefab}) at ({tipPos.x:F1}, {tipPos.y:F1}, {tipPos.z:F1}), edge={tipEdge.Entity}, gates=[{string.Join("; ", gateList)}]");

                    summary.OneWayTrapCount++;
                    summary.Diagnostics.Add(new NetworkDiagnosticItem
                    {
                        Kind = "OneWayTrap",
                        EdgeEntityIndex = tipEdge.Entity.Index,
                        X = tipPos.x,
                        Y = tipPos.y,
                        Z = tipPos.z,
                        LengthMeters = branchLen,
                        Title = ModLocalization.Translate("AutoBusLines.Status.DiagOneWayTitle", "One-Way Dead End / Trap"),
                        Detail = ModLocalization.Status("DiagOneWayDetail", "{0}m one-way road branch cannot complete a round-trip to a Bus Depot.", (int)math.round(branchLen))
                    });
                }
            }

            // 5. Count existing bus lines, stops, and report broken bus lines
            var lineQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Game.Routes.TransportLine>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new ComponentType[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                }
            });

            using (var lines = lineQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    Entity lineEnt = lines[i];
                    if (!EntityManager.HasComponent<PrefabRef>(lineEnt)) continue;
                    var prefabRef = EntityManager.GetComponentData<PrefabRef>(lineEnt);
                    if (!EntityManager.HasComponent<TransportLineData>(prefabRef.m_Prefab)) continue;
                    var lineData = EntityManager.GetComponentData<TransportLineData>(prefabRef.m_Prefab);
                    if (lineData.m_TransportType != TransportType.Bus || !lineData.m_PassengerTransport) continue;

                    summary.ExistingLineCount++;
                    if (EntityManager.HasBuffer<RouteSegment>(lineEnt))
                    {
                        var segs = EntityManager.GetBuffer<RouteSegment>(lineEnt);
                        for (int s = 0; s < segs.Length; s++)
                        {
                            Entity segEnt = segs[s].m_Segment;
                            if (!EntityManager.Exists(segEnt) || EntityManager.HasComponent<Deleted>(segEnt)) continue;
                            if (!IsSegmentPathPending(segEnt) && IsSegmentBrokenCompleted(segEnt))
                            {
                                summary.BrokenLineCount++;
                                float3 failPos = ResolveBrokenSegmentPosition(lineEnt, s);
                                string lineName = _nameSystem?.GetRenderedLabelName(lineEnt);
                                if (string.IsNullOrWhiteSpace(lineName))
                                    lineName = ModLocalization.Status("LineName", "Line {0}", lineEnt.Index);

                                summary.Diagnostics.Add(new NetworkDiagnosticItem
                                {
                                    Kind = "BrokenLine",
                                    EdgeEntityIndex = lineEnt.Index,
                                    X = failPos.x,
                                    Y = failPos.y,
                                    Z = failPos.z,
                                    Title = ModLocalization.Status("DiagBrokenLineTitle", "Broken Bus Line: {0}", lineName),
                                    Detail = ModLocalization.Translate("AutoBusLines.Status.DiagBrokenLineDetail", "Pathfinding failed between stops — run Repair in Settings or check road connections.")
                                });
                                break;
                            }
                        }
                    }
                }
            }

            var stopQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new ComponentType[]
                {
                    ComponentType.ReadOnly<Game.Routes.BusStop>(),
                    ComponentType.ReadOnly<Game.Routes.TransportStop>(),
                },
                None = new ComponentType[]
                {
                    ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<Game.Objects.OutsideConnection>(),
                    ComponentType.ReadOnly<Game.Net.OutsideConnection>(),
                }
            });
            summary.ExistingStopCount = stopQuery.CalculateEntityCount();

            summary.Issues = summary.DisconnectedIslandCount + summary.OneWayTrapCount + summary.BrokenLineCount +
                             (summary.BusDepotCount == 0 && summary.DisconnectedIslandCount == 0 ? 1 : 0);

            summary.CanPlan = summary.RoadEdgeCount > 0 &&
                              (summary.BusDepotCount > 0 || summary.BusStationCount > 0) &&
                              (summary.ReachableIslandCount > 0 || summary.BusStationCount > 0);

            if (summary.RoadEdgeCount == 0)
            {
                summary.PrimaryWarning = ModLocalization.Status("NoRoads", "No municipal paved roads found in city.");
            }
            else if (summary.BusDepotCount == 0 && summary.BusStationCount == 0)
            {
                summary.PrimaryWarning = ModLocalization.Status("NoDepot", "No Bus Depot or Bus Station found! Please build at least one Bus Depot or Bus Station first.");
            }
            else if (summary.BusDepotCount == 0)
            {
                summary.PrimaryWarning = ModLocalization.Translate("AutoBusLines.Status.NoBusDepotOnly", "No Bus Depot found! Build at least one Bus Depot so buses can dispatch onto your routes.");
            }
            else if (summary.ReachableIslandCount == 0)
            {
                summary.PrimaryWarning = ModLocalization.Status("NoDepotConnection", "Could not connect city roads to available transit depots.");
            }

            LatestDiagnostics = summary;
            return summary;
        }

        private float3 ResolveBrokenSegmentPosition(Entity lineEnt, int segmentIndex)
        {
            if (EntityManager.HasBuffer<RouteWaypoint>(lineEnt))
            {
                var wps = EntityManager.GetBuffer<RouteWaypoint>(lineEnt);
                if (wps.Length > 0)
                {
                    Entity wp = wps[math.clamp(segmentIndex, 0, wps.Length - 1)].m_Waypoint;
                    if (EntityManager.Exists(wp))
                    {
                        if (EntityManager.HasComponent<Game.Routes.Position>(wp))
                            return EntityManager.GetComponentData<Game.Routes.Position>(wp).m_Position;

                        if (EntityManager.HasComponent<Connected>(wp))
                        {
                            Entity stopEnt = EntityManager.GetComponentData<Connected>(wp).m_Connected;
                            if (EntityManager.Exists(stopEnt) && EntityManager.HasComponent<Transform>(stopEnt))
                                return EntityManager.GetComponentData<Transform>(stopEnt).m_Position;
                        }
                    }
                }
            }
            return float3.zero;
        }

        private int FindBuildingRoadSeedEdge(
            Entity buildingEnt,
            List<DiagRoadEdge> edgeRecords,
            Dictionary<Entity, int> edgeIndexByEntity,
            Dictionary<Entity, List<int>> nodeToEdges)
        {
            if (buildingEnt == Entity.Null || !EntityManager.Exists(buildingEnt))
                return -1;

            if (EntityManager.HasComponent<Building>(buildingEnt))
            {
                Entity roadEdge = EntityManager.GetComponentData<Building>(buildingEnt).m_RoadEdge;
                if (roadEdge != Entity.Null && edgeIndexByEntity.TryGetValue(roadEdge, out int directIdx))
                    return directIdx;
            }

            if (EntityManager.HasBuffer<Game.Net.SubNet>(buildingEnt))
            {
                var subNets = EntityManager.GetBuffer<Game.Net.SubNet>(buildingEnt);
                for (int i = 0; i < subNets.Length; i++)
                {
                    Entity sub = subNets[i].m_SubNet;
                    if (edgeIndexByEntity.TryGetValue(sub, out int subIdx))
                        return subIdx;
                    if (nodeToEdges.TryGetValue(sub, out var nodeEdges) && nodeEdges.Count > 0)
                        return nodeEdges[0];
                    if (EntityManager.HasComponent<Edge>(sub))
                    {
                        var subEdge = EntityManager.GetComponentData<Edge>(sub);
                        if (nodeToEdges.TryGetValue(subEdge.m_Start, out var sList) && sList.Count > 0)
                            return sList[0];
                        if (nodeToEdges.TryGetValue(subEdge.m_End, out var eList) && eList.Count > 0)
                            return eList[0];
                    }
                }
            }

            var anchors = new List<float3>(4);
            if (EntityManager.HasComponent<Transform>(buildingEnt))
                anchors.Add(EntityManager.GetComponentData<Transform>(buildingEnt).m_Position);

            if (EntityManager.HasBuffer<SpawnLocationElement>(buildingEnt))
            {
                var spawns = EntityManager.GetBuffer<SpawnLocationElement>(buildingEnt);
                for (int s = 0; s < spawns.Length; s++)
                {
                    Entity loc = spawns[s].m_SpawnLocation;
                    if (loc != Entity.Null && EntityManager.Exists(loc) && EntityManager.HasComponent<Transform>(loc))
                        anchors.Add(EntityManager.GetComponentData<Transform>(loc).m_Position);
                }
            }

            float bestDistSq = 75f * 75f;
            int bestIdx = -1;
            for (int e = 0; e < edgeRecords.Count; e++)
            {
                var rec = edgeRecords[e];
                bool hasCurve = rec.Entity != Entity.Null && EntityManager.Exists(rec.Entity) && EntityManager.HasComponent<Curve>(rec.Entity);
                Curve edgeCurve = hasCurve ? EntityManager.GetComponentData<Curve>(rec.Entity) : default;
                for (int a = 0; a < anchors.Count; a++)
                {
                    float dSq;
                    if (hasCurve)
                    {
                        float d = MathUtils.Distance(edgeCurve.m_Bezier.xz, anchors[a].xz, out _);
                        dSq = d * d;
                    }
                    else
                    {
                        dSq = math.min(
                            math.distancesq(rec.MidPos.xz, anchors[a].xz),
                            math.min(math.distancesq(rec.StartPos.xz, anchors[a].xz), math.distancesq(rec.EndPos.xz, anchors[a].xz)));
                    }
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestIdx = e;
                    }
                }
            }

            return bestIdx;
        }

        private static void EnqueueNodeNeighbors(Entity node, Dictionary<Entity, List<int>> nodeToEdges, bool[] visited, Queue<int> queue)
        {
            if (node == Entity.Null || !nodeToEdges.TryGetValue(node, out var list))
                return;
            for (int i = 0; i < list.Count; i++)
            {
                int nIdx = list[i];
                if (!visited[nIdx])
                {
                    visited[nIdx] = true;
                    queue.Enqueue(nIdx);
                }
            }
        }

        private static void AddEdgeToNodeMap(Dictionary<Entity, List<int>> map, Entity node, int edgeIdx)
        {
            if (node == Entity.Null)
                return;
            if (!map.TryGetValue(node, out var list))
            {
                list = new List<int>(4);
                map[node] = list;
            }
            list.Add(edgeIdx);
        }

        private static void EnqueueDirectedNeighbors(Entity node, Dictionary<Entity, List<int>> map, bool[] reachable, Queue<int> queue)
        {
            if (node == Entity.Null || !map.TryGetValue(node, out var list))
                return;
            for (int i = 0; i < list.Count; i++)
            {
                int nxt = list[i];
                if (!reachable[nxt])
                {
                    reachable[nxt] = true;
                    queue.Enqueue(nxt);
                }
            }
        }

        private static void CollectTrapNeighbors(
            Entity node,
            Dictionary<Entity, List<int>> nodeToEdges,
            List<DiagRoadEdge> edgeRecords,
            List<DiagRoadIsland> islands,
            bool[] fwdReachable,
            bool[] bwdReachable,
            HashSet<int> trapVisited,
            Queue<DiagRoadEdge> queue)
        {
            if (node == Entity.Null || !nodeToEdges.TryGetValue(node, out var list))
                return;
            for (int i = 0; i < list.Count; i++)
            {
                int idx = list[i];
                var rec = edgeRecords[idx];
                if (!rec.IsMunicipal || rec.IslandId < 0 || islands[rec.IslandId].DepotCount == 0)
                    continue;
                if (fwdReachable[idx] && bwdReachable[idx])
                    continue;
                if (trapVisited.Add(idx))
                    queue.Enqueue(rec);
            }
        }
    }
}
