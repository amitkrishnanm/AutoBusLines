using System;
using System.Collections.Generic;
using Colossal.Collections;
using Colossal.Logging;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Routes;
using Game.Tools;
using Game.Areas;
using Unity.Entities;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Edge = Game.Net.Edge;

namespace AutoBusLines
{
    public partial class BusLineGenerator
    {
        public string GetRoadStreetName(Entity roadEntity)
        {
            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return null;

            if (_nameSystem == null)
            {
                _nameSystem = World.GetOrCreateSystemManaged<Game.UI.NameSystem>();
            }

            try
            {
                // 1. Try to get the road's aggregate entity (where CS2 stores street names)
                if (EntityManager.HasComponent<Game.Net.Aggregated>(roadEntity))
                {
                    var agg = EntityManager.GetComponentData<Game.Net.Aggregated>(roadEntity);
                    if (agg.m_Aggregate != Entity.Null && EntityManager.Exists(agg.m_Aggregate))
                    {
                        string aggName = _nameSystem?.GetRenderedLabelName(agg.m_Aggregate);
                        if (IsValidStreetName(aggName))
                            return aggName.Trim();
                    }
                }

                // 2. Try directly on the road entity
                string directName = _nameSystem?.GetRenderedLabelName(roadEntity);
                if (IsValidStreetName(directName))
                    return directName.Trim();

                // 3. Fallback to BuildingUtils.GetAddress
                if (Game.Buildings.BuildingUtils.GetAddress(EntityManager, Entity.Null, roadEntity, 0.5f, out Entity addressRoad, out _))
                {
                    if (addressRoad != Entity.Null && EntityManager.Exists(addressRoad))
                    {
                        string addrName = _nameSystem?.GetRenderedLabelName(addressRoad);
                        if (IsValidStreetName(addrName))
                            return addrName.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                log.Warn($"GetRoadStreetName failed for road entity {roadEntity.Index}: {ex.Message}");
            }

            return null;
        }

        private static bool IsValidStreetName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            if (name.StartsWith("Assets.") || name.StartsWith("Roads.") || name.StartsWith("SubServices.") || name.StartsWith("Common."))
                return false;
            return true;
        }

        private bool TryFindExistingStopOnSpan(BlockSpan span,
            Dictionary<Entity, List<PlacedStop>> existingStopsByRoad, out PlacedStop foundStop)
        {
            foundStop = default;
            for (int e = 0; e < span.Edges.Count; e++)
            {
                var roadEntity = span.Edges[e].EdgeEntity;
                if (TryFindExistingStopOnRoad(roadEntity, span.MidPosition, span.HubEntity, existingStopsByRoad, out foundStop))
                {
                    return true;
                }
            }
            return false;
        }

        private bool TryFindExistingStopOnRoad(Entity roadEntity, float3 centerPos, Entity hubEntity,
            Dictionary<Entity, List<PlacedStop>> existingStopsByRoad, out PlacedStop foundStop)
        {
            foundStop = default;
            if (IsDrawbridge(roadEntity))
                return false;

            // 1. Check if attached road directly matches
            if (existingStopsByRoad.ContainsKey(roadEntity) && existingStopsByRoad[roadEntity].Count > 0)
            {
                foundStop = existingStopsByRoad[roadEntity][0];
                return true;
            }

            // 2. Check SubObject buffer on roadEntity
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(roadEntity))
            {
                var subObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(roadEntity);
                for (int sub = 0; sub < subObjects.Length; sub++)
                {
                    var subEnt = subObjects[sub].m_SubObject;
                    if (subEnt != Entity.Null &&
                        EntityManager.Exists(subEnt) &&
                        !EntityManager.HasComponent<Deleted>(subEnt) &&
                        !EntityManager.HasComponent<Game.Tools.Temp>(subEnt) &&
                        EntityManager.HasComponent<Game.Routes.TransportStop>(subEnt) &&
                        EntityManager.HasComponent<PrefabRef>(subEnt))
                    {
                        var p = EntityManager.GetComponentData<PrefabRef>(subEnt).m_Prefab;
                        if (EntityManager.HasComponent<TransportStopData>(p))
                        {
                            var td = EntityManager.GetComponentData<TransportStopData>(p);
                            if (td.m_TransportType == TransportType.Bus && td.m_PassengerTransport)
                            {
                                float3 sPos = centerPos;
                                float3 sFwd = new float3(0, 0, 1);
                                if (EntityManager.HasComponent<Game.Objects.Transform>(subEnt))
                                {
                                    var tForm = EntityManager.GetComponentData<Game.Objects.Transform>(subEnt);
                                    sPos = tForm.m_Position;
                                    sFwd = math.mul(tForm.m_Rotation, new float3(0, 0, 1));
                                }

                                foundStop = new PlacedStop
                                {
                                    StopEntity = subEnt,
                                    Position = sPos,
                                    Forward = sFwd,
                                    RoadEntity = roadEntity,
                                    HubEntity = hubEntity,
                                    AngleFromHub = 0f,
                                    DistFromHub = 0f,
                                    IsOutbound = true
                                };
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }

        private bool IsOneWayRoad(Entity roadEntity, out bool forwardFlow)
        {
            forwardFlow = true;
            if (EntityManager.HasBuffer<Game.Net.SubLane>(roadEntity))
            {
                var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(roadEntity);
                int forwardCarLanes = 0;
                int backwardCarLanes = 0;

                for (int i = 0; i < subLanes.Length; i++)
                {
                    var laneEntity = subLanes[i].m_SubLane;
                    if (EntityManager.HasComponent<Game.Net.CarLane>(laneEntity))
                    {
                        if (EntityManager.HasComponent<PrefabRef>(laneEntity))
                        {
                            var prefab = EntityManager.GetComponentData<PrefabRef>(laneEntity).m_Prefab;
                            if (EntityManager.HasComponent<Game.Prefabs.CarLaneData>(prefab))
                            {
                                var laneData = EntityManager.GetComponentData<Game.Prefabs.CarLaneData>(prefab);
                                if ((laneData.m_RoadTypes & Game.Net.RoadTypes.Car) == 0)
                                    continue; // Skip bicycle tracks and non-car lanes
                            }
                        }

                        var carLane = EntityManager.GetComponentData<Game.Net.CarLane>(laneEntity);
                        if ((carLane.m_Flags & Game.Net.CarLaneFlags.Twoway) != 0)
                        {
                            return false;
                        }

                        if ((carLane.m_Flags & Game.Net.CarLaneFlags.Invert) != 0)
                        {
                            backwardCarLanes++;
                        }
                        else
                        {
                            forwardCarLanes++;
                        }
                    }
                }

                if (forwardCarLanes > 0 && backwardCarLanes == 0)
                {
                    forwardFlow = true;
                    return true;
                }
                if (backwardCarLanes > 0 && forwardCarLanes == 0)
                {
                    forwardFlow = false;
                    return true;
                }
            }
            return false;
        }

        private bool IsDrawbridge(Entity roadEntity)
        {
            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return false;

            // 1. Direct PrefabRef check on roadEntity for MoveableBridgeData component
            if (EntityManager.HasComponent<PrefabRef>(roadEntity))
            {
                var prefabRef = EntityManager.GetComponentData<PrefabRef>(roadEntity);
                var prefab = prefabRef.m_Prefab;
                if (prefab != Entity.Null && EntityManager.Exists(prefab))
                {
                    if (EntityManager.HasComponent<Game.Prefabs.MoveableBridgeData>(prefab))
                        return true;

                    if (_prefabSystem != null)
                    {
                        string pName = _prefabSystem.GetPrefabName(prefab);
                        if (IsDrawbridgeName(pName))
                            return true;
                    }
                }
            }

            // 2. Check SubObjects on the roadEntity (movable bridge deck / lifting mechanisms)
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(roadEntity))
            {
                var subObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(roadEntity);
                for (int s = 0; s < subObjects.Length; s++)
                {
                    var sub = subObjects[s].m_SubObject;
                    if (sub != Entity.Null && EntityManager.Exists(sub) && EntityManager.HasComponent<PrefabRef>(sub))
                    {
                        var subPrefab = EntityManager.GetComponentData<PrefabRef>(sub).m_Prefab;
                        if (subPrefab != Entity.Null && EntityManager.Exists(subPrefab))
                        {
                            if (EntityManager.HasComponent<Game.Prefabs.MoveableBridgeData>(subPrefab))
                                return true;

                            if (_prefabSystem != null && IsDrawbridgeName(_prefabSystem.GetPrefabName(subPrefab)))
                                return true;
                        }
                    }
                }
            }

            return false;
        }

        private bool IsElevatedOrBridge(Entity roadEntity)
        {
            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return false;

            if (IsDrawbridge(roadEntity))
                return true;

            if (EntityManager.HasComponent<Game.Net.Composition>(roadEntity))
            {
                var comp = EntityManager.GetComponentData<Game.Net.Composition>(roadEntity);
                if (comp.m_Edge != Entity.Null && EntityManager.HasComponent<Game.Prefabs.NetCompositionData>(comp.m_Edge))
                {
                    var netComp = EntityManager.GetComponentData<Game.Prefabs.NetCompositionData>(comp.m_Edge);
                    if ((netComp.m_Flags.m_General & (CompositionFlags.General.Elevated | CompositionFlags.General.Tunnel)) != 0)
                        return true;
                }
            }

            if (EntityManager.HasComponent<PrefabRef>(roadEntity))
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(roadEntity).m_Prefab;
                if (prefab != Entity.Null && _prefabSystem != null)
                {
                    string name = _prefabSystem.GetPrefabName(prefab);
                    if (!string.IsNullOrEmpty(name) && name.IndexOf("Bridge", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            return false;
        }

        private static bool IsDrawbridgeName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            return name.IndexOf("Drawbridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("MoveableBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("MovableBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("OpeningBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Bascule", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("LiftBridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("SwingBridge", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool TryGetSpanPointAtDistance(BlockSpan span, float targetDist, out Entity edgeEntity, out float t, out float3 pos, out float3 tangent)
        {
            edgeEntity = Entity.Null;
            t = 0.5f;
            pos = float3.zero;
            tangent = new float3(0, 0, 1);

            if (span.Edges == null || span.Edges.Count == 0)
                return false;

            float acc = 0f;
            SpanEdge chosenEdge = span.Edges[span.Edges.Count - 1];
            float distInEdge = 0f;

            for (int e = 0; e < span.Edges.Count; e++)
            {
                var se = span.Edges[e];
                if (acc + se.Length >= targetDist || e == span.Edges.Count - 1)
                {
                    chosenEdge = se;
                    distInEdge = math.clamp(targetDist - acc, 0f, se.Length);
                    break;
                }
                acc += se.Length;
            }

            if (!EntityManager.HasComponent<Curve>(chosenEdge.EdgeEntity))
                return false;

            var curve = EntityManager.GetComponentData<Curve>(chosenEdge.EdgeEntity);
            float edgeLen = chosenEdge.Length;
            float safeFraction = (edgeLen > 0.001f) ? (distInEdge / edgeLen) : 0.5f;

            if (edgeLen >= 42.0f)
            {
                float minF = 20.0f / edgeLen;
                float maxF = 1.0f - (22.0f / edgeLen);
                safeFraction = math.clamp(safeFraction, minF, maxF);
            }
            else
            {
                safeFraction = math.clamp(safeFraction, 0.2f, 0.8f);
            }

            float actualT = chosenEdge.IsReversed ? (1.0f - safeFraction) : safeFraction;
            pos = MathUtils.Position(curve.m_Bezier, actualT);

            float3 cTan = MathUtils.Tangent(curve.m_Bezier, actualT);
            if (chosenEdge.IsReversed)
                cTan = -cTan;
            tangent = math.normalizesafe(cTan, new float3(0, 0, 1));

            edgeEntity = chosenEdge.EdgeEntity;
            t = actualT;
            return true;
        }

        private bool TryPlaceAlternatingKerbStop(BlockSpan span, Entity roadEntity, float t,
                                                 float3 roadPos, float3 corridorTan,
                                                 int spanOrderInCorridor,
                                                 CommittedStopIndex committedStops,
                                                 List<Entity> candidatePrefabs,
                                                 ref Unity.Mathematics.Random rng,
                                                 float minSpacingCap,
                                                 float effectiveSpacing,
                                                 bool planOnly,
                                                 int currentGlobalStopCount,
                                                 out PlacedStop placedStop,
                                                 Dictionary<Entity, int> placementCounts = null)
        {
            placedStop = default;
            if (IsElevatedOrBridge(roadEntity) || (span.IsDeadEnd && IsOneWayRoad(roadEntity, out _)))
                return false;

            float3 forward = ComputeStopForwardDirection(span, roadEntity, t, corridorTan, spanOrderInCorridor, out bool isReverseSide, out bool isOutbound);

            // Calculate road half-width dynamically from NetCompositionData to place stops accurately on the outer curb
            float roadHalfWidth = 6.0f;
            if (EntityManager.HasComponent<Game.Net.Composition>(roadEntity))
            {
                var comp = EntityManager.GetComponentData<Game.Net.Composition>(roadEntity);
                if (comp.m_Edge != Entity.Null && EntityManager.HasComponent<Game.Prefabs.NetCompositionData>(comp.m_Edge))
                {
                    var netComp = EntityManager.GetComponentData<Game.Prefabs.NetCompositionData>(comp.m_Edge);
                    if (netComp.m_Width > 2.0f)
                    {
                        roadHalfWidth = netComp.m_Width * 0.5f;
                    }
                }
            }

            // Check Left-Hand Traffic rule of the city
            bool isLeftHandTraffic = false;
            var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
            if (cityConfig != null)
            {
                isLeftHandTraffic = cityConfig.leftHandTraffic;
            }

            // Normal pointing towards the passenger boarding curb (right side for RHT, left side for LHT)
            float3 curbNormal = isLeftHandTraffic 
                ? new float3(-forward.z, 0f, forward.x) 
                : new float3(forward.z, 0f, -forward.x);

            // Sidewalk curb is typically at outer road boundary minus lane/curb inset
            float curbOffset = math.max(3.2f, roadHalfWidth - 1.2f);
            float3 stopPos = roadPos + curbNormal * curbOffset;

            // Pre-snap proximity check across all committed stops (same side & cross-curb).
            if (IsTooCloseToCommittedStop(stopPos, forward, span, effectiveSpacing, minSpacingCap, committedStops))
                return false;

            if (candidatePrefabs == null || candidatePrefabs.Count == 0)
            {
                FindBusStopPrefabs(out candidatePrefabs, out _);
            }

            if (candidatePrefabs == null || candidatePrefabs.Count == 0)
            {
                return false;
            }

            string selectedModel = Mod.setting != null ? Mod.setting.SelectedStopPrefab : "";
            bool isCurbsideOnly = (!string.IsNullOrEmpty(selectedModel) && selectedModel.Equals("Curbside", StringComparison.OrdinalIgnoreCase))
                || candidatePrefabs.TrueForAll(IsBusStopSign);

            // Check if road can support a bus shelter on the stop's curb side
            // In RHT: even span (not reverse) is on right side; odd span (reverse) is on left side
            // In LHT: reverse
            bool isStopOnRightSide = isLeftHandTraffic ? isReverseSide : !isReverseSide;

            Entity selectedPrefab = SelectStopPrefabAndCurbSnap(
                roadEntity, t, roadPos, curbNormal, stopPos, isStopOnRightSide,
                candidatePrefabs, isCurbsideOnly, ref rng,
                out float3 finalStopPos, out quaternion? snappedRotOverride, out float finalRoadT,
                placementCounts);

            if (selectedPrefab == Entity.Null)
            {
                return false;
            }

            // Re-check proximity after curb snap / longitudinal shift (which can shift up to 36m toward another stop).
            if (IsTooCloseToCommittedStop(finalStopPos, forward, span, effectiveSpacing, minSpacingCap, committedStops))
            {
                return false;
            }

            if (planOnly)
            {
                placedStop = new PlacedStop
                {
                    StopEntity = new Entity { Index = -(currentGlobalStopCount + 1), Version = 1 },
                    Position = finalStopPos,
                    Forward = forward,
                    RoadEntity = roadEntity,
                    HubEntity = span.HubEntity,
                    CorridorIndex = span.CorridorIndex,
                    SpanOrderInCorridor = spanOrderInCorridor,
                    AngleFromHub = 0f,
                    DistFromHub = 0f,
                    IsOutbound = isOutbound,
                    RoadT = finalRoadT,
                    PrefabEntity = selectedPrefab,
                    HasRotationOverride = snappedRotOverride.HasValue,
                    RotationOverride = snappedRotOverride ?? quaternion.identity,
                    IsStationBay = false,
                    IsPreExisting = false
                };
            }
            else
            {
                if (!TryCreateBusStopEntity(roadEntity, finalRoadT, finalStopPos, forward, span.HubEntity, span.CorridorIndex, spanOrderInCorridor, isOutbound, selectedPrefab, out placedStop, snappedRotOverride))
                    return false;
            }

            committedStops.Add(new CommittedStopInfo
            {
                Position = finalStopPos,
                Forward = forward,
                RoadEntity = roadEntity,
                CorridorIndex = span.CorridorIndex,
                SpanId = span.SpanId
            });

            return true;
        }

        private float3 ComputeStopForwardDirection(
            BlockSpan span,
            Entity roadEntity,
            float t,
            float3 corridorTan,
            int spanOrderInCorridor,
            out bool isReverseSide,
            out bool isOutbound)
        {
            isReverseSide = (spanOrderInCorridor % 2 != 0);
            float3 forward = math.lengthsq(corridorTan) < 0.001f ? span.MidTangent : corridorTan;

            if (IsOneWayRoad(roadEntity, out bool forwardFlow))
            {
                if (EntityManager.HasComponent<Game.Net.Curve>(roadEntity))
                {
                    float3 roadTan = MathUtils.Tangent(EntityManager.GetComponentData<Game.Net.Curve>(roadEntity).m_Bezier, t);
                    if (math.lengthsq(roadTan) > 0.001f)
                    {
                        roadTan = math.normalizesafe(new float3(roadTan.x, 0f, roadTan.z));
                        forward = forwardFlow ? roadTan : -roadTan;
                    }
                    else
                    {
                        forward = forwardFlow ? forward : -forward;
                    }
                }
                else
                {
                    forward = forwardFlow ? forward : -forward;
                }

                isOutbound = math.dot(forward, span.CorridorForwardTangent) >= 0f;
                return forward;
            }

            if (isReverseSide)
            {
                isOutbound = false;
                return -forward;
            }

            isOutbound = true;
            return forward;
        }

        private static bool IsTooCloseToCommittedStop(
            float3 pos,
            float3 forward,
            BlockSpan span,
            float effectiveSpacing,
            float minCollisionSpacing,
            CommittedStopIndex committedStops)
        {
            if (committedStops == null)
                return false;

            float3 flatFwd = math.normalizesafe(new float3(forward.x, 0f, forward.z));
            float sameCorridorMinDist = math.max(minCollisionSpacing, effectiveSpacing * 0.65f);
            float oppositeCurbMinDist = math.max(45.0f, math.min(minCollisionSpacing, effectiveSpacing * 0.35f));

            int cellRadius = math.max(1, (int)math.ceil(sameCorridorMinDist / CommittedStopIndex.CellSize));
            int centerX = (int)math.floor(pos.x / CommittedStopIndex.CellSize);
            int centerZ = (int)math.floor(pos.z / CommittedStopIndex.CellSize);

            for (int dx = -cellRadius; dx <= cellRadius; dx++)
            {
                for (int dz = -cellRadius; dz <= cellRadius; dz++)
                {
                    var cell = committedStops.GetCell(centerX + dx, centerZ + dz);
                    if (cell == null)
                        continue;

                    for (int k = 0; k < cell.Count; k++)
                    {
                        var c = cell[k];
                        float3 cFwd = math.normalizesafe(new float3(c.Forward.x, 0f, c.Forward.z));
                        bool sameDirection = math.lengthsq(flatFwd) > 0.001f &&
                                             math.lengthsq(cFwd) > 0.001f &&
                                             math.dot(flatFwd, cFwd) > 0.3f;

                        float3 delta = pos - c.Position;
                        delta.y = 0f;
                        float dist = math.length(delta);

                        float requiredDist = (c.SpanId >= 0 && c.SpanId == span.SpanId)
                            ? math.max(minCollisionSpacing, 45.0f)
                            : oppositeCurbMinDist;

                        if (sameDirection)
                        {
                            bool sameCorridor = span.CorridorIndex >= 0 && c.CorridorIndex == span.CorridorIndex;
                            float lateralDist = math.length(delta - cFwd * math.dot(delta, cFwd));
                            bool collinearSameCurb = lateralDist < 24.0f;

                            if (sameCorridor || collinearSameCurb)
                            {
                                requiredDist = math.max(requiredDist, sameCorridorMinDist);
                            }
                            else
                            {
                                requiredDist = math.max(requiredDist, minCollisionSpacing * 0.75f);
                            }
                        }
                        else if (span.CorridorIndex >= 0 && c.CorridorIndex == span.CorridorIndex)
                        {
                            requiredDist = math.max(requiredDist, math.clamp(effectiveSpacing * 0.35f, 45.0f, 120.0f));
                        }

                        if (dist < requiredDist)
                            return true;
                    }
                }
            }

            return false;
        }

        private static void RecordStopPrefabPlacement(Dictionary<Entity, int> placementCounts, Entity prefabEntity)
        {
            if (placementCounts == null || prefabEntity == Entity.Null)
                return;
            placementCounts.TryGetValue(prefabEntity, out int count);
            placementCounts[prefabEntity] = count + 1;
        }

        private static Entity PickBalancedCandidate(List<Entity> pool, Dictionary<Entity, int> placementCounts, ref Unity.Mathematics.Random rng)
        {
            if (pool == null || pool.Count == 0)
                return Entity.Null;
            if (pool.Count == 1)
                return pool[0];

            if (placementCounts == null)
                return pool[rng.NextInt(0, pool.Count)];

            int minCount = int.MaxValue;
            for (int i = 0; i < pool.Count; i++)
            {
                placementCounts.TryGetValue(pool[i], out int c);
                if (c < minCount)
                    minCount = c;
            }

            var tied = new List<Entity>(pool.Count);
            for (int i = 0; i < pool.Count; i++)
            {
                placementCounts.TryGetValue(pool[i], out int c);
                if (c == minCount)
                    tied.Add(pool[i]);
            }

            return (tied.Count > 1) ? tied[rng.NextInt(0, tied.Count)] : tied[0];
        }

        /// <summary>
        /// Selects a stop prefab exclusively from <paramref name="candidatePrefabs"/> using balanced count selection
        /// so multiple chosen models stay evenly distributed, and snaps it to the road curb.
        /// Never substitutes an unselected bus stop model outside <paramref name="candidatePrefabs"/>.
        /// </summary>
        private Entity SelectStopPrefabAndCurbSnap(
            Entity roadEntity,
            float t,
            float3 roadPos,
            float3 curbNormal,
            float3 defaultCurbPos,
            bool isStopOnRightSide,
            List<Entity> candidatePrefabs,
            bool isCurbsideOnly,
            ref Unity.Mathematics.Random rng,
            out float3 finalStopPos,
            out quaternion? snappedRotOverride,
            out float finalRoadT,
            Dictionary<Entity, int> placementCounts = null)
        {
            finalStopPos = defaultCurbPos;
            snappedRotOverride = null;
            finalRoadT = t;

            if (candidatePrefabs == null || candidatePrefabs.Count == 0)
                return Entity.Null;

            Entity selectedPrefab = PickBalancedCandidate(candidatePrefabs, placementCounts, ref rng);
            bool selectedIsSign = IsBusStopSign(selectedPrefab);

            // 1. Check the balanced candidate against strict shelter + curb-area fit (or sign/curbside snap).
            bool roadHasPavedSidewalk = false;
            bool roadSupportsShelter = (!selectedIsSign && !isCurbsideOnly) && CanRoadSupportBusShelter(
                roadEntity, isStopOnRightSide, selectedPrefab, t, roadPos, curbNormal, out roadHasPavedSidewalk);

            if ((selectedIsSign || isCurbsideOnly || roadSupportsShelter) && TrySnapAndAcceptStopPrefab(
                    roadEntity, t, roadPos, curbNormal, isStopOnRightSide, selectedPrefab,
                    allowOversize: false, placementCounts,
                    ref finalStopPos, ref snappedRotOverride, ref finalRoadT))
            {
                return selectedPrefab;
            }

            if (isCurbsideOnly)
            {
                for (int i = 0; i < candidatePrefabs.Count; i++)
                {
                    Entity cand = candidatePrefabs[i];
                    if (cand == selectedPrefab)
                        continue;
                    if (TrySnapAndAcceptStopPrefab(
                            roadEntity, t, roadPos, curbNormal, isStopOnRightSide, cand,
                            allowOversize: false, placementCounts,
                            ref finalStopPos, ref snappedRotOverride, ref finalRoadT))
                    {
                        return cand;
                    }
                }
                return Entity.Null;
            }

            // 3. Check other non-sign candidates in the user's pool (preferring least-used among fitting ones).
            if (candidatePrefabs.Count > 1)
            {
                var fittingShelters = new List<Entity>();
                for (int i = 0; i < candidatePrefabs.Count; i++)
                {
                    Entity cand = candidatePrefabs[i];
                    if (cand == selectedPrefab || IsBusStopSign(cand))
                        continue;
                    if (!CanRoadSupportBusShelter(roadEntity, isStopOnRightSide, cand, t, roadPos, curbNormal, out _))
                        continue;
                    if (TrySnapToRoadCurbAreaWithShift(roadEntity, t, roadPos, curbNormal, isStopOnRightSide, cand, out _, out _, out _, out _))
                    {
                        fittingShelters.Add(cand);
                    }
                }

                if (fittingShelters.Count > 0)
                {
                    Entity chosenShelter = PickBalancedCandidate(fittingShelters, placementCounts, ref rng);
                    if (TrySnapAndAcceptStopPrefab(
                            roadEntity, t, roadPos, curbNormal, isStopOnRightSide, chosenShelter,
                            allowOversize: false, placementCounts,
                            ref finalStopPos, ref snappedRotOverride, ref finalRoadT))
                    {
                        return chosenShelter;
                    }
                }
            }

            // 4. If no shelter in candidatePrefabs fits, try signs FROM candidatePrefabs ONLY (never unselected signs).
            var remainingSigns = new List<Entity>();
            for (int i = 0; i < candidatePrefabs.Count; i++)
            {
                if (IsBusStopSign(candidatePrefabs[i]))
                    remainingSigns.Add(candidatePrefabs[i]);
            }
            while (remainingSigns.Count > 0)
            {
                Entity signCand = PickSelectedSignPrefab(remainingSigns, selectedPrefab, placementCounts, ref rng);
                if (signCand == Entity.Null)
                    break;
                if (TrySnapAndAcceptStopPrefab(
                        roadEntity, t, roadPos, curbNormal, isStopOnRightSide, signCand,
                        allowOversize: false, placementCounts,
                        ref finalStopPos, ref snappedRotOverride, ref finalRoadT))
                {
                    return signCand;
                }
                remainingSigns.Remove(signCand);
            }

            // 5. User explicitly selected only non-sign model(s):
            // keep the user's selected prefab ONLY if it snaps cleanly to a non-conflicting buildable sidewalk strip.
            if (TrySnapAndAcceptStopPrefab(
                    roadEntity, t, roadPos, curbNormal, isStopOnRightSide, selectedPrefab,
                    allowOversize: false, placementCounts,
                    ref finalStopPos, ref snappedRotOverride, ref finalRoadT))
            {
                return selectedPrefab;
            }

            return Entity.Null;
        }

        private bool TrySnapAndAcceptStopPrefab(
            Entity roadEntity,
            float roadT,
            float3 roadPos,
            float3 curbNormal,
            bool isStopOnRightSide,
            Entity prefabEntity,
            bool allowOversize,
            Dictionary<Entity, int> placementCounts,
            ref float3 finalStopPos,
            ref quaternion? snappedRotOverride,
            ref float finalRoadT)
        {
            if (!TrySnapToRoadCurbAreaWithShift(
                    roadEntity, roadT, roadPos, curbNormal, isStopOnRightSide, prefabEntity,
                    out float3 areaPos, out quaternion areaRot, out float areaT, out _, allowOversize: allowOversize))
            {
                return false;
            }

            finalStopPos = areaPos;
            snappedRotOverride = areaRot;
            finalRoadT = areaT;
            RecordStopPrefabPlacement(placementCounts, prefabEntity);
            return true;
        }

        private Entity PickSelectedSignPrefab(List<Entity> candidatePrefabs, Entity preferredThemeEntity, Dictionary<Entity, int> placementCounts, ref Unity.Mathematics.Random rng)
        {
            var signCandidates = new List<Entity>();
            for (int i = 0; i < candidatePrefabs.Count; i++)
            {
                if (IsBusStopSign(candidatePrefabs[i]))
                    signCandidates.Add(candidatePrefabs[i]);
            }

            if (signCandidates.Count == 0)
                return Entity.Null;

            if (preferredThemeEntity != Entity.Null && signCandidates.Count > 1)
            {
                string targetName = GetPrefabName(preferredThemeEntity);
                if (targetName.StartsWith("NA_", StringComparison.OrdinalIgnoreCase))
                {
                    var naSigns = signCandidates.FindAll(s => GetPrefabName(s).StartsWith("NA_", StringComparison.OrdinalIgnoreCase));
                    if (naSigns.Count > 0)
                        return PickBalancedCandidate(naSigns, placementCounts, ref rng);
                }
                else if (targetName.StartsWith("EU_", StringComparison.OrdinalIgnoreCase))
                {
                    var euSigns = signCandidates.FindAll(s => GetPrefabName(s).StartsWith("EU_", StringComparison.OrdinalIgnoreCase));
                    if (euSigns.Count > 0)
                        return PickBalancedCandidate(euSigns, placementCounts, ref rng);
                }
            }

            return PickBalancedCandidate(signCandidates, placementCounts, ref rng);
        }

        private string FormatPlacedStopPrefabBreakdown(IEnumerable<Entity> prefabEntities)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in prefabEntities)
            {
                if (p == Entity.Null) continue;
                string name = GetPrefabName(p);
                if (string.IsNullOrEmpty(name)) name = $"Entity#{p.Index}";
                counts.TryGetValue(name, out int prev);
                counts[name] = prev + 1;
            }

            if (counts.Count == 0)
                return "none";

            var parts = new List<string>();
            foreach (var kv in counts)
            {
                parts.Add($"{kv.Key} x{kv.Value}");
            }
            return string.Join(", ", parts);
        }

        private float ComputeStopSnapRadius(Entity stopPrefabEntity, in NetCompositionData netComp)
        {
            if (stopPrefabEntity == Entity.Null || !EntityManager.HasComponent<ObjectGeometryData>(stopPrefabEntity))
                return 0f;

            var geom = EntityManager.GetComponentData<ObjectGeometryData>(stopPrefabEntity);
            bool isStanding = (geom.m_Flags & Game.Objects.GeometryFlags.Standing) != 0;
            float radius = isStanding
                ? math.max(0f, geom.m_LegSize.z * 0.5f + geom.m_LegOffset.y)
                : math.max(0f, geom.m_Size.z * 0.5f);

            if (isStanding && geom.m_LegSize.y <= netComp.m_HeightRange.max)
            {
                radius = math.max(radius, geom.m_Size.z * 0.5f);
            }

            return radius;
        }

        private static readonly float[] CurbShiftMeters = { 16f, -16f, 24f, -24f, 36f, -36f };

        /// <summary>
        /// Attempts to snap onto the road's buildable curb area at the requested curve parameter,
        /// probing short longitudinal shifts along the same edge if blocked (e.g. near a tram stop
        /// or an adjacent Area road ConnectionLane such as a parking lot or depot driveway).
        /// </summary>
        private bool TrySnapToRoadCurbAreaWithShift(
            Entity roadEntity,
            float roadT,
            float3 approxRoadCenter,
            float3 approxCurbNormal,
            bool isRightSide,
            Entity stopPrefabEntity,
            out float3 snappedPos,
            out quaternion snappedRot,
            out float snappedRoadT,
            out bool hadBuildableArea,
            bool allowOversize = false)
        {
            if (TrySnapToRoadCurbArea(
                    roadEntity, roadT, approxRoadCenter, approxCurbNormal, isRightSide, stopPrefabEntity,
                    out snappedPos, out snappedRot, out snappedRoadT, out hadBuildableArea, allowOversize))
            {
                return true;
            }

            if (!hadBuildableArea || !EntityManager.HasComponent<Curve>(roadEntity))
                return false;

            var roadCurve = EntityManager.GetComponentData<Curve>(roadEntity);
            float roadLength = MathUtils.Length(roadCurve.m_Bezier.xz);
            if (roadLength <= 20f)
                return false;

            for (int i = 0; i < CurbShiftMeters.Length; i++)
            {
                float shiftedT = math.clamp(roadT + CurbShiftMeters[i] / roadLength, 0.15f, 0.85f);
                if (math.abs(shiftedT - roadT) * roadLength < 8f)
                    continue;

                float3 shiftedCenter = MathUtils.Position(roadCurve.m_Bezier, shiftedT);
                float2 tangentXZ = math.normalizesafe(MathUtils.Tangent(roadCurve.m_Bezier, shiftedT).xz);
                float2 rightXZ = MathUtils.Right(tangentXZ);
                float sideSign = math.dot(rightXZ, approxCurbNormal.xz) >= 0f ? 1f : -1f;
                float3 shiftedCurbNormal = math.lengthsq(rightXZ) > 0.001f
                    ? new float3(rightXZ.x * sideSign, 0f, rightXZ.y * sideSign)
                    : approxCurbNormal;

                if (TrySnapToRoadCurbArea(
                        roadEntity, shiftedT, shiftedCenter, shiftedCurbNormal, isRightSide, stopPrefabEntity,
                        out snappedPos, out snappedRot, out snappedRoadT, out _, allowOversize))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TrySnapToRoadCurbArea(
            Entity roadEntity,
            float roadT,
            float3 approxRoadCenter,
            float3 approxCurbNormal,
            bool isRightSide,
            Entity stopPrefabEntity,
            out float3 snappedPos,
            out quaternion snappedRot,
            out float snappedRoadT,
            out bool hadBuildableArea,
            bool allowOversize = false)
        {
            snappedPos = default;
            snappedRot = quaternion.identity;
            snappedRoadT = roadT;
            hadBuildableArea = false;

            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return false;
            if (!EntityManager.HasComponent<Composition>(roadEntity) ||
                !EntityManager.HasComponent<EdgeGeometry>(roadEntity) ||
                !EntityManager.HasComponent<Curve>(roadEntity))
                return false;

            var comp = EntityManager.GetComponentData<Composition>(roadEntity);
            if (comp.m_Edge == Entity.Null ||
                !EntityManager.HasComponent<NetCompositionData>(comp.m_Edge) ||
                !EntityManager.HasBuffer<NetCompositionArea>(comp.m_Edge))
                return false;

            var netComp = EntityManager.GetComponentData<NetCompositionData>(comp.m_Edge);
            if (netComp.m_Width <= 0.01f)
                return false;

            var areas = EntityManager.GetBuffer<NetCompositionArea>(comp.m_Edge);
            if (areas.Length == 0)
                return false;

            var edgeGeom = EntityManager.GetComponentData<EdgeGeometry>(roadEntity);
            var roadCurve = EntityManager.GetComponentData<Curve>(roadEntity);
            float radius = ComputeStopSnapRadius(stopPrefabEntity, in netComp);

            float2 curbDir = math.normalizesafe(approxCurbNormal.xz);
            float2 outerBoundaryXZ = approxRoadCenter.xz + curbDir * (netComp.m_Width * 0.5f);
            bool hasRouteSnap = TryFindRouteCurbSnapPos(
                in edgeGeom, comp.m_Edge, in netComp, outerBoundaryXZ, stopPrefabEntity,
                out float3 routeSnapPos, out float3 carLaneCenterPos, out float carLaneHalfWidth);
            float2 targetXZ = hasRouteSnap ? routeSnapPos.xz : outerBoundaryXZ;

            float bestDistSq = float.MaxValue;
            bool found = false;
            float3 bestPos = default;
            float2 bestDirXZ = default;

            Game.Areas.SearchSystem areaSearchSystem = null;
            NativeQuadTree<AreaSearchItem, QuadTreeBoundsXZ> areaSearchTree = default;
            bool acquiredAreaTree = false;

            try
            {
                for (int segIdx = 0; segIdx < 2; segIdx++)
                {
                    var seg = (segIdx == 0) ? edgeGeom.m_Start : edgeGeom.m_End;

                    for (int i = 0; i < areas.Length; i++)
                    {
                        var area = areas[i];
                        if ((area.m_Flags & NetAreaFlags.Buildable) == 0 || (area.m_Flags & NetAreaFlags.Median) != 0)
                            continue;

                        // Verify geometric side against approxCurbNormal when provided; fallback to m_Position.x sign
                        Bezier4x3 areaCurve = MathUtils.Lerp(seg.m_Left, seg.m_Right, area.m_Position.x / netComp.m_Width + 0.5f);
                        MathUtils.Distance(areaCurve.xz, targetXZ, out float segT);
                        float3 candidatePos = MathUtils.Position(areaCurve, segT);

                        if (math.lengthsq(approxCurbNormal.xz) > 0.001f)
                        {
                            if (math.dot(candidatePos.xz - approxRoadCenter.xz, approxCurbNormal.xz) <= 0f)
                                continue;
                        }
                        else
                        {
                            bool areaIsRight = area.m_Position.x > 0f;
                            if (areaIsRight != isRightSide)
                                continue;
                        }

                        hadBuildableArea = true;

                        // Must match CS2 AttachPositionSystem & ObjectToolSystem fit requirement unless explicitly overridden for oversized user-selected shelters
                        if (!allowOversize && radius >= area.m_Width * 0.51f)
                            continue;

                        float2 tanXZ = math.normalizesafe(MathUtils.Tangent(areaCurve, segT).xz);
                        if (math.lengthsq(tanXZ) < 0.0001f)
                            continue;

                        float2 dirXZ = ((area.m_Flags & NetAreaFlags.Invert) != 0)
                            ? MathUtils.Right(tanXZ)
                            : MathUtils.Left(tanXZ);

                        float3 snapLinePos = MathUtils.Position(
                            MathUtils.Lerp(seg.m_Left, seg.m_Right, area.m_SnapPosition.x / netComp.m_Width + 0.5f),
                            segT);
                        float maxLength = math.max(0f, math.min(
                            area.m_Width * 0.5f,
                            math.abs(area.m_SnapPosition.x - area.m_Position.x) + area.m_SnapWidth * 0.5f) - radius);

                        candidatePos.xz += MathUtils.ClampLength(snapLinePos.xz - candidatePos.xz, maxLength);
                        if (hasRouteSnap)
                        {
                            float maxLength2 = math.max(0f, area.m_SnapWidth * 0.5f - radius);
                            candidatePos.xz += MathUtils.ClampLength(routeSnapPos.xz - candidatePos.xz, maxLength2);
                        }
                        candidatePos.y += area.m_Position.y;

                        if (HasConflictingNonBusStopNearPosition(roadEntity, candidatePos, candidatePos.xz - approxRoadCenter.xz, minClearance: 14f))
                            continue;

                        if (!acquiredAreaTree)
                        {
                            areaSearchSystem = World.GetExistingSystemManaged<Game.Areas.SearchSystem>();
                            if (areaSearchSystem != null)
                            {
                                areaSearchTree = areaSearchSystem.GetSearchTree(true, out JobHandle areaDeps);
                                areaDeps.Complete();
                                acquiredAreaTree = true;
                            }
                        }

                        if (acquiredAreaTree && HasCompetingAreaRoadConnection(
                                roadEntity, candidatePos, carLaneCenterPos, carLaneHalfWidth, areaSearchTree))
                        {
                            continue;
                        }

                        float dSq = math.distancesq(candidatePos.xz, targetXZ);
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestPos = candidatePos;
                            bestDirXZ = dirXZ;
                            found = true;
                        }
                    }
                }
            }
            finally
            {
                if (acquiredAreaTree)
                    areaSearchSystem.AddSearchTreeReader(default);
            }

            if (!found)
                return false;

            snappedPos = bestPos;
            snappedRot = ToolUtils.CalculateRotation(bestDirXZ);
            MathUtils.Distance(roadCurve.m_Bezier.xz, bestPos.xz, out snappedRoadT);
            return true;
        }

        private struct AreaRoadConnectionHazardIterator : INativeQuadTreeIterator<AreaSearchItem, QuadTreeBoundsXZ>, IUnsafeQuadTreeIterator<AreaSearchItem, QuadTreeBoundsXZ>
        {
            public EntityManager EntityManager;
            public Bounds2 SearchBounds;
            public float2 PosXZ;
            public float PosY;
            public float MaxHazardDist;
            public bool FoundHazard;

            public bool Intersect(QuadTreeBoundsXZ bounds)
            {
                return !FoundHazard && MathUtils.Intersect(bounds.m_Bounds.xz, SearchBounds);
            }

            public void Iterate(QuadTreeBoundsXZ bounds, AreaSearchItem areaItem)
            {
                if (FoundHazard || !MathUtils.Intersect(bounds.m_Bounds.xz, SearchBounds))
                    return;

                Entity areaEntity = areaItem.m_Area;
                if (!EntityManager.HasBuffer<Game.Areas.Node>(areaEntity) ||
                    !EntityManager.HasBuffer<Game.Areas.Triangle>(areaEntity) ||
                    !EntityManager.HasBuffer<Game.Net.SubLane>(areaEntity))
                {
                    return;
                }

                var triangles = EntityManager.GetBuffer<Game.Areas.Triangle>(areaEntity, true);
                if (areaItem.m_Triangle < 0 || areaItem.m_Triangle >= triangles.Length)
                    return;

                var nodes = EntityManager.GetBuffer<Game.Areas.Node>(areaEntity, true);
                Triangle3 tri = AreaUtils.GetTriangle3(nodes, triangles[areaItem.m_Triangle]);
                float triDist = MathUtils.Distance(tri.xz, PosXZ, out float2 triT);
                if (triDist > MaxHazardDist)
                    return;

                float3 triPos = MathUtils.Position(tri, triT);
                if (math.abs(triPos.y - PosY) > 4.0f)
                    return;

                var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(areaEntity, true);
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity laneEntity = subLanes[i].m_SubLane;
                    if (!EntityManager.HasComponent<Game.Net.ConnectionLane>(laneEntity) ||
                        !EntityManager.HasComponent<Curve>(laneEntity))
                    {
                        continue;
                    }

                    var connLane = EntityManager.GetComponentData<Game.Net.ConnectionLane>(laneEntity);
                    if ((connLane.m_Flags & ConnectionLaneFlags.Road) == 0 ||
                        (connLane.m_RoadTypes & RoadTypes.Car) == 0)
                    {
                        continue;
                    }

                    Curve laneCurve = EntityManager.GetComponentData<Curve>(laneEntity);
                    if (MathUtils.Intersect(tri.xz, laneCurve.m_Bezier.a.xz, out _) ||
                        MathUtils.Intersect(tri.xz, laneCurve.m_Bezier.d.xz, out _))
                    {
                        FoundHazard = true;
                        return;
                    }
                }
            }
        }

        private bool HasCompetingAreaRoadConnection(
            Entity roadEntity,
            float3 candidatePos,
            float3 fallbackCarCenterPos,
            float fallbackCarHalfWidth,
            NativeQuadTree<AreaSearchItem, QuadTreeBoundsXZ> areaSearchTree)
        {
            float carDist = ComputeRoadCarLaneDistance(roadEntity, candidatePos.xz, fallbackCarCenterPos, fallbackCarHalfWidth);
            float maxHazardDist = carDist + 0.15f;
            float2 expand = new float2(maxHazardDist, maxHazardDist);

            var iterator = new AreaRoadConnectionHazardIterator
            {
                EntityManager = EntityManager,
                SearchBounds = new Bounds2(candidatePos.xz - expand, candidatePos.xz + expand),
                PosXZ = candidatePos.xz,
                PosY = candidatePos.y,
                MaxHazardDist = maxHazardDist,
                FoundHazard = false
            };

            areaSearchTree.Iterate(ref iterator);
            return iterator.FoundHazard;
        }

        private float ComputeRoadCarLaneDistance(
            Entity roadEntity,
            float2 posXZ,
            float3 fallbackCarCenterPos,
            float fallbackCarHalfWidth)
        {
            float minDist = float.MaxValue;
            if (EntityManager.HasBuffer<Game.Net.SubLane>(roadEntity))
            {
                var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(roadEntity, true);
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity laneEnt = subLanes[i].m_SubLane;
                    if (laneEnt == Entity.Null ||
                        EntityManager.HasComponent<Game.Net.SlaveLane>(laneEnt) ||
                        !EntityManager.HasComponent<Game.Net.CarLane>(laneEnt) ||
                        !EntityManager.HasComponent<Curve>(laneEnt) ||
                        !EntityManager.HasComponent<PrefabRef>(laneEnt))
                    {
                        continue;
                    }

                    Entity lanePrefab = EntityManager.GetComponentData<PrefabRef>(laneEnt).m_Prefab;
                    if (lanePrefab == Entity.Null || !EntityManager.HasComponent<CarLaneData>(lanePrefab))
                        continue;

                    var cld = EntityManager.GetComponentData<CarLaneData>(lanePrefab);
                    if ((cld.m_RoadTypes & (RoadTypes.Car | RoadTypes.Bicycle)) == 0)
                        continue;

                    float halfWidth = EntityManager.HasComponent<NetLaneData>(lanePrefab)
                        ? EntityManager.GetComponentData<NetLaneData>(lanePrefab).m_Width * 0.5f
                        : 0f;
                    Curve c = EntityManager.GetComponentData<Curve>(laneEnt);
                    float dist = MathUtils.Distance(c.m_Bezier.xz, posXZ, out _);
                    dist = math.max(0f, dist - halfWidth);
                    if (dist < minDist)
                        minDist = dist;
                }
            }

            if (minDist < float.MaxValue)
                return minDist;

            return fallbackCarHalfWidth > 0f || math.lengthsq(fallbackCarCenterPos) > 0.001f
                ? math.max(0f, math.distance(posXZ, fallbackCarCenterPos.xz) - fallbackCarHalfWidth)
                : 4.0f;
        }

        /// <summary>
        /// Mirrors Game.Objects.AttachPositionSystem.SnapRouteLane to find the curb-side edge
        /// of the road's nearest matching vehicle lane so stops pull inward toward the carriageway
        /// curb instead of sitting at the outer road boundary near adjacent Area ConnectionLanes.
        /// </summary>
        private bool TryFindRouteCurbSnapPos(
            in EdgeGeometry edgeGeom,
            Entity edgeComposition,
            in NetCompositionData netComp,
            float2 outerBoundaryXZ,
            Entity stopPrefabEntity,
            out float3 routeSnapPos,
            out float3 carLaneCenterPos,
            out float carLaneHalfWidth)
        {
            routeSnapPos = default;
            carLaneCenterPos = default;
            carLaneHalfWidth = 0f;
            if (edgeComposition == Entity.Null || !EntityManager.HasBuffer<NetCompositionLane>(edgeComposition))
                return false;

            RoadTypes requiredRoadTypes = RoadTypes.Car;
            RouteConnectionType connType = RouteConnectionType.Road;
            if (stopPrefabEntity != Entity.Null && EntityManager.HasComponent<RouteConnectionData>(stopPrefabEntity))
            {
                var rcd = EntityManager.GetComponentData<RouteConnectionData>(stopPrefabEntity);
                if (rcd.m_RouteConnectionType != RouteConnectionType.None)
                {
                    connType = rcd.m_RouteConnectionType;
                    if (rcd.m_RouteRoadType != RoadTypes.None)
                        requiredRoadTypes = rcd.m_RouteRoadType;
                }
            }

            if (connType != RouteConnectionType.Road)
                return false;

            var netLanes = EntityManager.GetBuffer<NetCompositionLane>(edgeComposition, true);
            float bestDistSq = float.MaxValue;
            bool found = false;

            for (int segIdx = 0; segIdx < 2; segIdx++)
            {
                var seg = (segIdx == 0) ? edgeGeom.m_Start : edgeGeom.m_End;
                for (int i = 0; i < netLanes.Length; i++)
                {
                    var lane = netLanes[i];
                    if ((lane.m_Flags & LaneFlags.Road) == 0 || lane.m_Lane == Entity.Null)
                        continue;

                    if (!EntityManager.HasComponent<CarLaneData>(lane.m_Lane))
                        continue;

                    var carLaneData = EntityManager.GetComponentData<CarLaneData>(lane.m_Lane);
                    if ((carLaneData.m_RoadTypes & requiredRoadTypes) == 0)
                        continue;

                    Bezier4x3 laneCurve = MathUtils.Lerp(seg.m_Left, seg.m_Right, lane.m_Position.x / netComp.m_Width + 0.5f);
                    float distSq = MathUtils.Distance(laneCurve.xz, outerBoundaryXZ, out float laneT);
                    if (distSq >= bestDistSq)
                        continue;

                    float3 curvePos = MathUtils.Position(laneCurve, laneT);
                    float2 tangentXZ = math.normalizesafe(MathUtils.Tangent(laneCurve, laneT).xz);
                    float2 rightXZ = MathUtils.Right(tangentXZ);
                    float laneWidth = EntityManager.HasComponent<NetLaneData>(lane.m_Lane)
                        ? EntityManager.GetComponentData<NetLaneData>(lane.m_Lane).m_Width
                        : 0f;
                    float curbOffsetX = lane.m_Position.x + laneWidth * math.select(0.25f, -0.25f, math.dot(outerBoundaryXZ - curvePos.xz, rightXZ) < 0f);
                    Bezier4x3 curbEdgeCurve = MathUtils.Lerp(seg.m_Left, seg.m_Right, curbOffsetX / netComp.m_Width + 0.5f);

                    bestDistSq = distSq;
                    routeSnapPos = MathUtils.Position(curbEdgeCurve, laneT);
                    carLaneCenterPos = curvePos;
                    carLaneHalfWidth = laneWidth * 0.5f;
                    found = true;
                }
            }

            return found;
        }

        private bool HasConflictingNonBusStopNearPosition(Entity roadEntity, float3 candidatePos, float2 curbOutwardXZ, float minClearance = 14f)
        {
            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return false;

            if (HasConflictingNonBusStopOnEdge(roadEntity, candidatePos, curbOutwardXZ, minClearance))
                return true;

            if (!EntityManager.HasComponent<Edge>(roadEntity))
                return false;

            var edge = EntityManager.GetComponentData<Edge>(roadEntity);
            Entity[] nodes = { edge.m_Start, edge.m_End };
            for (int n = 0; n < nodes.Length; n++)
            {
                Entity node = nodes[n];
                if (node == Entity.Null || !EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                    continue;

                var connected = EntityManager.GetBuffer<ConnectedEdge>(node);
                for (int c = 0; c < connected.Length; c++)
                {
                    Entity adjEdge = connected[c].m_Edge;
                    if (adjEdge == Entity.Null || adjEdge == roadEntity || !EntityManager.Exists(adjEdge))
                        continue;

                    if (HasConflictingNonBusStopOnEdge(adjEdge, candidatePos, curbOutwardXZ, minClearance))
                        return true;
                }
            }

            return false;
        }

        private bool HasConflictingNonBusStopOnEdge(Entity edgeEntity, float3 candidatePos, float2 curbOutwardXZ, float minClearance)
        {
            if (edgeEntity == Entity.Null || !EntityManager.Exists(edgeEntity) || !EntityManager.HasBuffer<Game.Objects.SubObject>(edgeEntity))
                return false;

            var subObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(edgeEntity);
            if (subObjects.Length == 0)
                return false;

            bool hasCurve = EntityManager.HasComponent<Curve>(edgeEntity);
            Curve roadCurve = hasCurve ? EntityManager.GetComponentData<Curve>(edgeEntity) : default;
            bool hasOutward = math.lengthsq(curbOutwardXZ) > 0.001f;

            for (int i = 0; i < subObjects.Length; i++)
            {
                Entity subEnt = subObjects[i].m_SubObject;
                if (subEnt == Entity.Null || !EntityManager.Exists(subEnt) || EntityManager.HasComponent<Deleted>(subEnt))
                    continue;

                if (!EntityManager.HasComponent<Game.Routes.TransportStop>(subEnt) || !EntityManager.HasComponent<PrefabRef>(subEnt))
                    continue;

                Entity prefab = EntityManager.GetComponentData<PrefabRef>(subEnt).m_Prefab;
                if (prefab == Entity.Null || !EntityManager.HasComponent<TransportStopData>(prefab))
                    continue;

                var td = EntityManager.GetComponentData<TransportStopData>(prefab);
                if (td.m_TransportType == TransportType.Bus)
                    continue;

                if (!EntityManager.HasComponent<Game.Objects.Transform>(subEnt))
                    continue;

                float3 subPos = EntityManager.GetComponentData<Game.Objects.Transform>(subEnt).m_Position;
                float dist = math.distance(subPos.xz, candidatePos.xz);
                if (dist < 6f)
                    return true;

                if (dist >= minClearance)
                    continue;

                if (!hasOutward || !hasCurve)
                    return true;

                MathUtils.Distance(roadCurve.m_Bezier.xz, subPos.xz, out float subT);
                float3 subCenter = MathUtils.Position(roadCurve.m_Bezier, subT);
                float2 subOffsetXZ = subPos.xz - subCenter.xz;
                // Center median tram platforms sit across travel lanes from outer curbside bus stops
                if (math.lengthsq(subOffsetXZ) < 1.8f * 1.8f)
                    continue;

                if (math.dot(subOffsetXZ, curbOutwardXZ) >= 0f)
                    return true;
            }

            return false;
        }

        private bool CanRoadSupportBusShelter(
            Entity roadEntity,
            bool isRightSide,
            Entity candidateShelterPrefab,
            float roadT,
            float3 approxRoadCenter,
            float3 approxCurbNormal,
            out bool hasPavedSidewalk)
        {
            hasPavedSidewalk = false;

            if (roadEntity == Entity.Null || !EntityManager.Exists(roadEntity))
                return false;

            // 1. Check if the road is an alley, gravel/unpaved, or highway by prefab name
            if (EntityManager.HasComponent<PrefabRef>(roadEntity))
            {
                var prefabRef = EntityManager.GetComponentData<PrefabRef>(roadEntity);
                string pName = GetPrefabName(prefabRef.m_Prefab);
                if (!string.IsNullOrEmpty(pName))
                {
                    if (pName.IndexOf("Alley", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Gravel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Dirt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Unpaved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Freeway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Motorway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return false;
                    }
                }
            }

            // 2. Check Composition, NetCompositionData, and NetCompositionArea buildable curb fit
            if (EntityManager.HasComponent<Composition>(roadEntity))
            {
                var comp = EntityManager.GetComponentData<Composition>(roadEntity);
                if (comp.m_Edge != Entity.Null && EntityManager.HasComponent<NetCompositionData>(comp.m_Edge))
                {
                    var netComp = EntityManager.GetComponentData<NetCompositionData>(comp.m_Edge);

                    // Gravel or unpaved road surfaces cannot support bus shelters
                    if ((netComp.m_Flags.m_General & CompositionFlags.General.Gravel) != 0)
                        return false;

                    // Roads with total width <= 10m (like 8m alleys) are too narrow for bus shelters
                    if (netComp.m_Width <= 10.0f)
                        return false;

                    // Resolve geometric side relative to road curve tangent when approxCurbNormal is available
                    bool actualRoadRight = isRightSide;
                    if (math.lengthsq(approxCurbNormal.xz) > 0.001f && EntityManager.HasComponent<Curve>(roadEntity))
                    {
                        var curve = EntityManager.GetComponentData<Curve>(roadEntity);
                        float2 curveTanXZ = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, roadT).xz);
                        if (math.lengthsq(curveTanXZ) > 0.0001f)
                        {
                            actualRoadRight = math.dot(MathUtils.Right(curveTanXZ), math.normalizesafe(approxCurbNormal.xz)) >= 0f;
                        }
                    }

                    // Check sidewalk presence: prefer authoritative NetCompositionArea geometry when available,
                    // avoiding LHT Invert asymmetry false-rejects on NetCompositionData.m_Flags sides.
                    if (EntityManager.HasBuffer<NetCompositionArea>(comp.m_Edge))
                    {
                        var areas = EntityManager.GetBuffer<NetCompositionArea>(comp.m_Edge);
                        if (areas.Length > 0)
                        {
                            float requiredRadius = (candidateShelterPrefab != Entity.Null)
                                ? ComputeStopSnapRadius(candidateShelterPrefab, in netComp)
                                : 0f;
                            bool hasFittingArea = false;
                            for (int i = 0; i < areas.Length; i++)
                            {
                                var area = areas[i];
                                if ((area.m_Flags & NetAreaFlags.Buildable) != 0 && (area.m_Flags & NetAreaFlags.Median) == 0)
                                {
                                    bool sideMatches = (actualRoadRight && area.m_Position.x > 0f) || (!actualRoadRight && area.m_Position.x < 0f);
                                    if (!sideMatches)
                                        continue;

                                    hasPavedSidewalk = true;

                                    bool widthFits = (requiredRadius > 0f)
                                        ? (requiredRadius < area.m_Width * 0.51f)
                                        : (area.m_Width >= 1.5f);
                                    if (widthFits)
                                    {
                                        hasFittingArea = true;
                                        break;
                                    }
                                }
                            }
                            if (!hasFittingArea)
                                return false;
                        }
                        else
                        {
                            bool compInverted = (netComp.m_Flags.m_General & CompositionFlags.General.Invert) != 0;
                            bool sideFlagRight = compInverted ? !actualRoadRight : actualRoadRight;
                            var sideFlags = sideFlagRight ? netComp.m_Flags.m_Right : netComp.m_Flags.m_Left;
                            if ((sideFlags & (CompositionFlags.Side.Sidewalk | CompositionFlags.Side.WideSidewalk)) == 0)
                                return false;
                            hasPavedSidewalk = true;
                        }
                    }
                    else
                    {
                        bool compInverted = (netComp.m_Flags.m_General & CompositionFlags.General.Invert) != 0;
                        bool sideFlagRight = compInverted ? !actualRoadRight : actualRoadRight;
                        var sideFlags = sideFlagRight ? netComp.m_Flags.m_Right : netComp.m_Flags.m_Left;
                        if ((sideFlags & (CompositionFlags.Side.Sidewalk | CompositionFlags.Side.WideSidewalk)) == 0)
                            return false;
                        hasPavedSidewalk = true;
                    }
                }
            }

            return true;
        }

        private bool IsBusStopSign(Entity prefabEntity)
        {
            if (prefabEntity == Entity.Null || !EntityManager.Exists(prefabEntity))
                return false;

            string name = GetPrefabName(prefabEntity);
            if (!string.IsNullOrEmpty(name))
            {
                // Explicit sign checks
                if (name.IndexOf("Sign", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Pole", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.Equals("EU_BusStop01", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NA_BusStop01", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Explicit shelter checks
                if (name.IndexOf("Shelter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Bicycle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Bike", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.Equals("EU_BusStop02", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("NA_BusStop02", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Geometry check fallback for modded assets
            if (EntityManager.HasComponent<ObjectGeometryData>(prefabEntity))
            {
                var geom = EntityManager.GetComponentData<ObjectGeometryData>(prefabEntity);
                // Signs typically have small footprint (depth < 1.0m, width < 2.0m)
                if (geom.m_Size.z < 1.0f && geom.m_Size.x < 2.0f)
                    return true;
            }

            return false;
        }

        private HashSet<Entity> _deferredPlaceStopsRoads = null;

        private bool TryCreateBusStopEntity(Entity roadEntity, float t, float3 pos, float3 forward, Entity hubEntity, int corridorIndex, int spanOrderInCorridor, bool isOutbound, Entity busStopPrefabEntity, out PlacedStop stop, quaternion? overrideRotation = null, bool markRoadUpdated = true)
        {
            stop = default;
            if (IsElevatedOrBridge(roadEntity))
                return false;

            quaternion rot;
            if (overrideRotation.HasValue)
            {
                rot = overrideRotation.Value;
            }
            else
            {
                // Rotation: bus stop should face directly toward the road centerline from the curb
                float3 toRoad = float3.zero;
                if (EntityManager.HasComponent<Curve>(roadEntity))
                {
                    var roadCurve = EntityManager.GetComponentData<Curve>(roadEntity);
                    float3 roadCenter = MathUtils.Position(roadCurve.m_Bezier, t);
                    toRoad = math.normalizesafe(new float3(roadCenter.x - pos.x, 0f, roadCenter.z - pos.z));
                }

                if (math.lengthsq(toRoad) < 0.001f)
                {
                    var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
                    bool isLeftHandTraffic = cityConfig != null && cityConfig.leftHandTraffic;
                    float3 curbNormal = isLeftHandTraffic
                        ? new float3(-forward.z, 0f, forward.x)
                        : new float3(forward.z, 0f, -forward.x);
                    toRoad = -curbNormal;
                }

                rot = quaternion.LookRotationSafe(toRoad, new float3(0, 1, 0));
            }

            if (!EntityManager.HasComponent<ObjectData>(busStopPrefabEntity))
            {
                log.Error($"Bus stop prefab {busStopPrefabEntity.Index} is missing ObjectData component.");
                return false;
            }

            var objectData = EntityManager.GetComponentData<ObjectData>(busStopPrefabEntity);
            if (!objectData.m_Archetype.Valid)
            {
                log.Error($"Bus stop prefab {busStopPrefabEntity.Index} has invalid ObjectData archetype.");
                return false;
            }

            // 1. Create runtime world object entity from prefab's registered archetype
            Entity stopEntity = EntityManager.CreateEntity(objectData.m_Archetype);

            // 2. Set prefab reference & runtime transform
            EntityManager.SetComponentData(stopEntity, new PrefabRef(busStopPrefabEntity));
            EntityManager.SetComponentData(stopEntity, new Game.Objects.Transform(pos, rot));

            if (EntityManager.HasComponent<PseudoRandomSeed>(stopEntity))
            {
                ushort seedVal = (ushort)(((uint)stopEntity.Index * 73856093u ^ (uint)busStopPrefabEntity.Index * 19349663u) | 1u);
                EntityManager.SetComponentData(stopEntity, new PseudoRandomSeed(seedVal));
            }

            if (EntityManager.HasComponent<ObjectGeometryData>(busStopPrefabEntity))
            {
                var geomData = EntityManager.GetComponentData<ObjectGeometryData>(busStopPrefabEntity);
                if ((geomData.m_Flags & Game.Objects.GeometryFlags.Physical) != 0 &&
                    !EntityManager.HasComponent<Game.Objects.Surface>(stopEntity))
                {
                    EntityManager.AddComponentData(stopEntity, default(Game.Objects.Surface));
                }
            }

            SyncStopElevationWithRoad(stopEntity, roadEntity);

            if (EntityManager.HasComponent<CustomMeshColor>(stopEntity))
            {
                EntityManager.SetComponentEnabled<CustomMeshColor>(stopEntity, false);
            }

            // 3. Set transport stop properties
            if (EntityManager.HasComponent<TransportStopData>(busStopPrefabEntity))
            {
                var stopData = EntityManager.GetComponentData<TransportStopData>(busStopPrefabEntity);
                EntityManager.SetComponentData(stopEntity, new Game.Routes.TransportStop
                {
                    m_ComfortFactor = stopData.m_ComfortFactor,
                    m_LoadingFactor = stopData.m_LoadingFactor
                });
            }
            else
            {
                EntityManager.SetComponentData(stopEntity, new Game.Routes.TransportStop { m_ComfortFactor = 0.5f, m_LoadingFactor = 1.0f });
            }

            // 4. Set road attachment using exact XZ curve projection matching vanilla GenerateObjectsSystem.CreateAttached
            float attachedCurvePos = t;
            if (EntityManager.HasComponent<Curve>(roadEntity))
            {
                var roadCurve = EntityManager.GetComponentData<Curve>(roadEntity);
                MathUtils.Distance(roadCurve.m_Bezier.xz, pos.xz, out attachedCurvePos);
            }

            if (!EntityManager.HasComponent<Attached>(stopEntity))
                EntityManager.AddComponentData(stopEntity, new Attached(roadEntity, Entity.Null, attachedCurvePos));
            else
                EntityManager.SetComponentData(stopEntity, new Attached(roadEntity, Entity.Null, attachedCurvePos));

            if (EntityManager.HasComponent<Game.Common.Owner>(stopEntity))
                EntityManager.RemoveComponent<Game.Common.Owner>(stopEntity);

            // Register stopEntity in roadEntity's SubObject dynamic buffer and mark road updated
            DynamicBuffer<Game.Objects.SubObject> roadSubObjects;
            if (!EntityManager.HasBuffer<Game.Objects.SubObject>(roadEntity))
            {
                roadSubObjects = EntityManager.AddBuffer<Game.Objects.SubObject>(roadEntity);
            }
            else
            {
                roadSubObjects = EntityManager.GetBuffer<Game.Objects.SubObject>(roadEntity);
            }

            bool alreadyInSubObjects = false;
            for (int s = 0; s < roadSubObjects.Length; s++)
            {
                if (roadSubObjects[s].m_SubObject == stopEntity)
                {
                    alreadyInSubObjects = true;
                    break;
                }
            }
            if (!alreadyInSubObjects)
            {
                roadSubObjects.Add(new Game.Objects.SubObject(stopEntity));
            }

            if (markRoadUpdated)
            {
                if (_deferredPlaceStopsRoads != null)
                    _deferredPlaceStopsRoads.Add(roadEntity);
                else
                    MarkRoadUpdatedWithNodes(roadEntity);
            }

            // Ensure BusStop marker tag exists for bus transport systems
            if (!EntityManager.HasComponent<Game.Routes.BusStop>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(Game.Routes.BusStop));

            // 5. Ensure ConnectedRoute buffer and BoardingVehicle component exist
            if (!EntityManager.HasBuffer<ConnectedRoute>(stopEntity))
                EntityManager.AddBuffer<ConnectedRoute>(stopEntity);

            if (!EntityManager.HasComponent<BoardingVehicle>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(BoardingVehicle));

            // 6. Add lifecycle tags for rendering and spatial search indexing
            if (!EntityManager.HasComponent<Game.Objects.Object>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(Game.Objects.Object));
            if (!EntityManager.HasComponent<Created>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(Created));
            if (!EntityManager.HasComponent<Updated>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(Updated));
            if (!EntityManager.HasComponent<BatchesUpdated>(stopEntity))
                EntityManager.AddComponentData(stopEntity, default(BatchesUpdated));

            stop = new PlacedStop
            {
                StopEntity = stopEntity,
                Position = pos,
                Forward = forward,
                RoadEntity = roadEntity,
                HubEntity = hubEntity,
                CorridorIndex = corridorIndex,
                SpanOrderInCorridor = spanOrderInCorridor,
                AngleFromHub = 0f,
                DistFromHub = 0f,
                IsOutbound = isOutbound,
                RoadT = t,
                PrefabEntity = busStopPrefabEntity,
                IsStationBay = false,
                IsPreExisting = false
            };
            return true;
        }

        private List<RoadCorridor> BuildCorridors()
        {
            var corridors = new List<RoadCorridor>();
            var visitedEdges = new HashSet<Entity>();

            var nodeToEdges = new Dictionary<Entity, List<EdgeEndpoint>>();

            for (int i = 0; i < _roadScanner.RoadSegments.Length; i++)
            {
                var roadEntity = _roadScanner.RoadSegments[i];
                if (!EntityManager.HasComponent<Edge>(roadEntity) || !EntityManager.HasComponent<Curve>(roadEntity))
                    continue;

                var edge = EntityManager.GetComponentData<Edge>(roadEntity);
                var curve = EntityManager.GetComponentData<Curve>(roadEntity);

                float3 startTan = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 0f), new float3(0, 0, 1));
                float3 endTan = -math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 1f), new float3(0, 0, 1));

                if (edge.m_Start != Entity.Null)
                {
                    if (!nodeToEdges.ContainsKey(edge.m_Start))
                        nodeToEdges[edge.m_Start] = new List<EdgeEndpoint>();
                    nodeToEdges[edge.m_Start].Add(new EdgeEndpoint { EdgeEntity = roadEntity, IsStartNode = true, OutwardTangent = startTan });
                }

                if (edge.m_End != Entity.Null)
                {
                    if (!nodeToEdges.ContainsKey(edge.m_End))
                        nodeToEdges[edge.m_End] = new List<EdgeEndpoint>();
                    nodeToEdges[edge.m_End].Add(new EdgeEndpoint { EdgeEntity = roadEntity, IsStartNode = false, OutwardTangent = endTan });
                }
            }

            for (int i = 0; i < _roadScanner.RoadSegments.Length; i++)
            {
                var seedEntity = _roadScanner.RoadSegments[i];
                if (visitedEdges.Contains(seedEntity))
                    continue;
                if (!EntityManager.HasComponent<Edge>(seedEntity) || !EntityManager.HasComponent<Curve>(seedEntity))
                    continue;

                var corridor = new RoadCorridor();

                var seedCurve = EntityManager.GetComponentData<Curve>(seedEntity);
                var seedEdge = EntityManager.GetComponentData<Edge>(seedEntity);
                float seedLen = MathUtils.Length(seedCurve.m_Bezier);

                corridor.Segments.Add(new RoadSegmentChain { RoadEntity = seedEntity, Length = seedLen, IsReversed = false });
                corridor.TotalLength += seedLen;
                visitedEdges.Add(seedEntity);

                // Trace forward
                Entity currentEndNode = seedEdge.m_End;
                float3 currentHeading = math.normalizesafe(MathUtils.Tangent(seedCurve.m_Bezier, 1f), new float3(0, 0, 1));

                while (currentEndNode != Entity.Null && nodeToEdges.ContainsKey(currentEndNode))
                {
                    var candidates = nodeToEdges[currentEndNode];
                    Entity bestNextEdge = Entity.Null;
                    bool bestIsReversed = false;
                    Entity nextEndNode = Entity.Null;
                    float3 nextHeading = currentHeading;
                    float bestAlignment = 0.50f;

                    for (int c = 0; c < candidates.Count; c++)
                    {
                        var cand = candidates[c];
                        if (visitedEdges.Contains(cand.EdgeEntity))
                            continue;

                        float alignment = math.dot(currentHeading, cand.OutwardTangent);
                        if (alignment > bestAlignment)
                        {
                            bestAlignment = alignment;
                            bestNextEdge = cand.EdgeEntity;
                            bestIsReversed = !cand.IsStartNode;

                            var candEdge = EntityManager.GetComponentData<Edge>(cand.EdgeEntity);
                            nextEndNode = cand.IsStartNode ? candEdge.m_End : candEdge.m_Start;

                            var candCurve = EntityManager.GetComponentData<Curve>(cand.EdgeEntity);
                            nextHeading = cand.IsStartNode
                                ? math.normalizesafe(MathUtils.Tangent(candCurve.m_Bezier, 1f), new float3(0, 0, 1))
                                : -math.normalizesafe(MathUtils.Tangent(candCurve.m_Bezier, 0f), new float3(0, 0, 1));
                        }
                    }

                    if (bestNextEdge != Entity.Null)
                    {
                        var nextCurve = EntityManager.GetComponentData<Curve>(bestNextEdge);
                        float nextLen = MathUtils.Length(nextCurve.m_Bezier);
                        corridor.Segments.Add(new RoadSegmentChain { RoadEntity = bestNextEdge, Length = nextLen, IsReversed = bestIsReversed });
                        corridor.TotalLength += nextLen;
                        visitedEdges.Add(bestNextEdge);
                        currentEndNode = nextEndNode;
                        currentHeading = nextHeading;
                    }
                    else
                    {
                        break;
                    }
                }

                // Trace backward
                Entity currentStartNode = seedEdge.m_Start;
                float3 currentBackwardHeading = -math.normalizesafe(MathUtils.Tangent(seedCurve.m_Bezier, 0f), new float3(0, 0, 1));

                while (currentStartNode != Entity.Null && nodeToEdges.ContainsKey(currentStartNode))
                {
                    var candidates = nodeToEdges[currentStartNode];
                    Entity bestPrevEdge = Entity.Null;
                    bool bestIsReversed = false;
                    Entity nextStartNode = Entity.Null;
                    float3 nextBackwardHeading = currentBackwardHeading;
                    float bestAlignment = 0.50f;

                    for (int c = 0; c < candidates.Count; c++)
                    {
                        var cand = candidates[c];
                        if (visitedEdges.Contains(cand.EdgeEntity))
                            continue;

                        float alignment = math.dot(currentBackwardHeading, cand.OutwardTangent);
                        if (alignment > bestAlignment)
                        {
                            bestAlignment = alignment;
                            bestPrevEdge = cand.EdgeEntity;
                            bestIsReversed = cand.IsStartNode;

                            var candEdge = EntityManager.GetComponentData<Edge>(cand.EdgeEntity);
                            nextStartNode = cand.IsStartNode ? candEdge.m_End : candEdge.m_Start;

                            var candCurve = EntityManager.GetComponentData<Curve>(cand.EdgeEntity);
                            nextBackwardHeading = cand.IsStartNode
                                ? -math.normalizesafe(MathUtils.Tangent(candCurve.m_Bezier, 1f), new float3(0, 0, 1))
                                : math.normalizesafe(MathUtils.Tangent(candCurve.m_Bezier, 0f), new float3(0, 0, 1));
                        }
                    }

                    if (bestPrevEdge != Entity.Null)
                    {
                        var prevCurve = EntityManager.GetComponentData<Curve>(bestPrevEdge);
                        float prevLen = MathUtils.Length(prevCurve.m_Bezier);
                        corridor.Segments.Insert(0, new RoadSegmentChain { RoadEntity = bestPrevEdge, Length = prevLen, IsReversed = bestIsReversed });
                        corridor.TotalLength += prevLen;
                        visitedEdges.Add(bestPrevEdge);
                        currentStartNode = nextStartNode;
                        currentBackwardHeading = nextBackwardHeading;
                    }
                    else
                    {
                        break;
                    }
                }

                corridors.Add(corridor);
            }

            return corridors;
        }

        private float3 GetCorridorEndpoint(RoadCorridor corr, bool isStart)
        {
            if (corr.Segments.Count == 0)
                return float3.zero;

            var seg = isStart ? corr.Segments[0] : corr.Segments[corr.Segments.Count - 1];
            if (EntityManager.HasComponent<Curve>(seg.RoadEntity))
            {
                var curve = EntityManager.GetComponentData<Curve>(seg.RoadEntity);
                if (isStart)
                    return seg.IsReversed ? MathUtils.Position(curve.m_Bezier, 1f) : MathUtils.Position(curve.m_Bezier, 0f);
                else
                    return seg.IsReversed ? MathUtils.Position(curve.m_Bezier, 0f) : MathUtils.Position(curve.m_Bezier, 1f);
            }
            return float3.zero;
        }

        private struct SpanNodeConnection
        {
            public Entity EdgeEntity;
            public bool IsStartNode;
        }

        private List<BlockSpan> BuildBlockSpans(List<RoadCorridor> corridors)
        {
            var blockSpans = new List<BlockSpan>();
            var visitedEdges = new HashSet<Entity>();

            // Map each edge to its Corridor Index and Corridor Total Length for priority
            var edgeToCorridorIndex = new Dictionary<Entity, int>();
            var edgeToCorridorLength = new Dictionary<Entity, float>();
            for (int c = 0; c < corridors.Count; c++)
            {
                var corr = corridors[c];
                for (int s = 0; s < corr.Segments.Count; s++)
                {
                    edgeToCorridorIndex[corr.Segments[s].RoadEntity] = c;
                    edgeToCorridorLength[corr.Segments[s].RoadEntity] = corr.TotalLength;
                }
            }

            // Build node degree and adjacency for drivable roads
            var nodeToConnections = new Dictionary<Entity, List<SpanNodeConnection>>();
            for (int i = 0; i < _roadScanner.RoadSegments.Length; i++)
            {
                var roadEntity = _roadScanner.RoadSegments[i];
                if (!EntityManager.HasComponent<Edge>(roadEntity) || !EntityManager.HasComponent<Curve>(roadEntity))
                    continue;

                var edge = EntityManager.GetComponentData<Edge>(roadEntity);
                if (edge.m_Start != Entity.Null)
                {
                    if (!nodeToConnections.ContainsKey(edge.m_Start))
                        nodeToConnections[edge.m_Start] = new List<SpanNodeConnection>();
                    nodeToConnections[edge.m_Start].Add(new SpanNodeConnection { EdgeEntity = roadEntity, IsStartNode = true });
                }

                if (edge.m_End != Entity.Null)
                {
                    if (!nodeToConnections.ContainsKey(edge.m_End))
                        nodeToConnections[edge.m_End] = new List<SpanNodeConnection>();
                    nodeToConnections[edge.m_End].Add(new SpanNodeConnection { EdgeEntity = roadEntity, IsStartNode = false });
                }
            }

            int spanIdCounter = 0;
            int mergedDegree2Count = 0;

            for (int i = 0; i < _roadScanner.RoadSegments.Length; i++)
            {
                var seedEntity = _roadScanner.RoadSegments[i];
                if (visitedEdges.Contains(seedEntity))
                    continue;
                if (!EntityManager.HasComponent<Edge>(seedEntity) || !EntityManager.HasComponent<Curve>(seedEntity))
                    continue;

                var seedEdge = EntityManager.GetComponentData<Edge>(seedEntity);
                var seedCurve = EntityManager.GetComponentData<Curve>(seedEntity);
                float seedLen = MathUtils.Length(seedCurve.m_Bezier);

                var spanEdges = new List<SpanEdge>();
                spanEdges.Add(new SpanEdge { EdgeEntity = seedEntity, IsReversed = false, Length = seedLen });
                visitedEdges.Add(seedEntity);

                // 1. Trace forward through degree-2 pass-through nodes
                Entity currentEndNode = seedEdge.m_End;
                Entity currentEdge = seedEntity;

                while (currentEndNode != Entity.Null &&
                       nodeToConnections.ContainsKey(currentEndNode) &&
                       nodeToConnections[currentEndNode].Count == 2)
                {
                    var conns = nodeToConnections[currentEndNode];
                    Entity nextEdge = Entity.Null;
                    bool nextIsStart = false;

                    for (int c = 0; c < conns.Count; c++)
                    {
                        if (conns[c].EdgeEntity != currentEdge)
                        {
                            nextEdge = conns[c].EdgeEntity;
                            nextIsStart = conns[c].IsStartNode;
                            break;
                        }
                    }

                    if (nextEdge == Entity.Null || visitedEdges.Contains(nextEdge))
                        break;
                    if (!EntityManager.HasComponent<Edge>(nextEdge) || !EntityManager.HasComponent<Curve>(nextEdge))
                        break;

                    // Do not merge across bridge/elevated boundary so land roads keep their own spans
                    if (IsElevatedOrBridge(currentEdge) != IsElevatedOrBridge(nextEdge))
                        break;

                    var nextEdgeData = EntityManager.GetComponentData<Edge>(nextEdge);
                    var nextCurve = EntityManager.GetComponentData<Curve>(nextEdge);
                    float nextLen = MathUtils.Length(nextCurve.m_Bezier);

                    bool isReversed = !nextIsStart;
                    spanEdges.Add(new SpanEdge { EdgeEntity = nextEdge, IsReversed = isReversed, Length = nextLen });
                    visitedEdges.Add(nextEdge);
                    mergedDegree2Count++;

                    currentEdge = nextEdge;
                    currentEndNode = nextIsStart ? nextEdgeData.m_End : nextEdgeData.m_Start;
                }

                // 2. Trace backward through degree-2 pass-through nodes
                Entity currentStartNode = seedEdge.m_Start;
                currentEdge = seedEntity;

                while (currentStartNode != Entity.Null &&
                       nodeToConnections.ContainsKey(currentStartNode) &&
                       nodeToConnections[currentStartNode].Count == 2)
                {
                    var conns = nodeToConnections[currentStartNode];
                    Entity prevEdge = Entity.Null;
                    bool prevIsStart = false;

                    for (int c = 0; c < conns.Count; c++)
                    {
                        if (conns[c].EdgeEntity != currentEdge)
                        {
                            prevEdge = conns[c].EdgeEntity;
                            prevIsStart = conns[c].IsStartNode;
                            break;
                        }
                    }

                    if (prevEdge == Entity.Null || visitedEdges.Contains(prevEdge))
                        break;
                    if (!EntityManager.HasComponent<Edge>(prevEdge) || !EntityManager.HasComponent<Curve>(prevEdge))
                        break;

                    // Do not merge across bridge/elevated boundary so land roads keep their own spans
                    if (IsElevatedOrBridge(currentEdge) != IsElevatedOrBridge(prevEdge))
                        break;

                    var prevEdgeData = EntityManager.GetComponentData<Edge>(prevEdge);
                    var prevCurve = EntityManager.GetComponentData<Curve>(prevEdge);
                    float prevLen = MathUtils.Length(prevCurve.m_Bezier);

                    bool isReversed = prevIsStart;
                    spanEdges.Insert(0, new SpanEdge { EdgeEntity = prevEdge, IsReversed = isReversed, Length = prevLen });
                    visitedEdges.Add(prevEdge);
                    mergedDegree2Count++;

                    currentEdge = prevEdge;
                    currentStartNode = prevIsStart ? prevEdgeData.m_End : prevEdgeData.m_Start;
                }

                // 3. Compute total length and find exact midpoint along the multi-edge span
                float totalLength = 0f;
                for (int e = 0; e < spanEdges.Count; e++)
                {
                    totalLength += spanEdges[e].Length;
                }

                int startDegree = (currentStartNode != Entity.Null && nodeToConnections.TryGetValue(currentStartNode, out var startConns)) ? startConns.Count : 0;
                int endDegree = (currentEndNode != Entity.Null && nodeToConnections.TryGetValue(currentEndNode, out var endConns)) ? endConns.Count : 0;

                // Also count highway/gravel/other road ConnectedEdges so streets bounded by highways aren't treated as isolated dead-ends
                if (startDegree <= 1 && currentStartNode != Entity.Null)
                    startDegree = Math.Max(startDegree, CountConnectedRoadEdges(currentStartNode));
                if (endDegree <= 1 && currentEndNode != Entity.Null)
                    endDegree = Math.Max(endDegree, CountConnectedRoadEdges(currentEndNode));

                // Exclude isolated road spans where both ends are dead ends (no network connectivity)
                if (startDegree <= 1 && endDegree <= 1)
                {
                    log.Info($"Excluded isolated road span (both ends dead-end): Length {totalLength:F1}m, Edges {spanEdges.Count}");
                    continue;
                }

                bool isDeadEnd = (startDegree <= 1 || endDegree <= 1);

                // Safe Center-Edge Stop Placement:
                // NEVER place stops near edge boundary nodes or intersection conflict zones.
                // A bus stopping box requires 15m vehicle length + 5m clearance.
                // We pick the best host edge in spanEdges (preferring length >= 42m, closest to span center)
                // and place the stop at safeT (clamped to >= 20m from start node and >= 22m from end node).
                SpanEdge bestEdge = spanEdges[0];
                float targetSpanDist = totalLength * 0.5f;

                // 1. Identify if any edge has length >= 42m (room for 20m start clearance + 22m end clearance)
                bool hasEligibleEdge = false;
                for (int e = 0; e < spanEdges.Count; e++)
                {
                    if (spanEdges[e].Length >= 42.0f)
                    {
                        hasEligibleEdge = true;
                        break;
                    }
                }

                if (hasEligibleEdge)
                {
                    // Pick the eligible edge whose center is closest to span midpoint
                    float bestSpanDistDiff = float.MaxValue;
                    float accDist = 0f;
                    for (int e = 0; e < spanEdges.Count; e++)
                    {
                        var se = spanEdges[e];
                        float edgeCenterSpanDist = accDist + se.Length * 0.5f;
                        if (se.Length >= 42.0f)
                        {
                            float diff = math.abs(edgeCenterSpanDist - targetSpanDist);
                            if (diff < bestSpanDistDiff)
                            {
                                bestSpanDistDiff = diff;
                                bestEdge = se;
                            }
                        }
                        accDist += se.Length;
                    }
                }
                else
                {
                    // If no edge is >= 42m, pick the longest edge in the span
                    for (int e = 1; e < spanEdges.Count; e++)
                    {
                        if (spanEdges[e].Length > bestEdge.Length)
                            bestEdge = spanEdges[e];
                    }
                }

                float bestLen = bestEdge.Length;
                float safeT = 0.5f;
                if (bestLen >= 42.0f)
                {
                    float minT = 20.0f / bestLen;
                    float maxT = 1.0f - (22.0f / bestLen);
                    safeT = math.clamp(0.5f, minT, maxT);
                }
                else
                {
                    safeT = 0.5f;
                }

                float actualT = bestEdge.IsReversed ? (1.0f - safeT) : safeT;
                var bestCurve = EntityManager.GetComponentData<Curve>(bestEdge.EdgeEntity);

                Entity midEdge = bestEdge.EdgeEntity;
                float midT = actualT;
                float3 midPos = MathUtils.Position(bestCurve.m_Bezier, actualT);

                float3 curveTan = MathUtils.Tangent(bestCurve.m_Bezier, actualT);
                if (bestEdge.IsReversed)
                    curveTan = -curveTan;

                float3 midTan = math.normalizesafe(curveTan, new float3(0, 0, 1));

                // Determine nearest Hub for this span based on its midpoint
                Entity nearestHub = Entity.Null;
                float minDistance = float.MaxValue;
                for (int j = 0; j < _depotFinder.AllHubs.Length; j++)
                {
                    var hub = _depotFinder.AllHubs[j];
                    float dist = math.distance(midPos, hub.Position);
                    if (hub.IsStation) dist *= 0.85f;
                    if (dist < minDistance)
                    {
                        minDistance = dist;
                        nearestHub = hub.HubEntity;
                    }
                }

                int corrIdx = -1;
                float corrLen = 0f;
                if (edgeToCorridorIndex.ContainsKey(midEdge))
                {
                    corrIdx = edgeToCorridorIndex[midEdge];
                    corrLen = edgeToCorridorLength[midEdge];
                }
                else
                {
                    for (int e = 0; e < spanEdges.Count; e++)
                    {
                        if (edgeToCorridorIndex.ContainsKey(spanEdges[e].EdgeEntity))
                        {
                            corrIdx = edgeToCorridorIndex[spanEdges[e].EdgeEntity];
                            corrLen = edgeToCorridorLength[spanEdges[e].EdgeEntity];
                            break;
                        }
                    }
                }

                // Compute start and end tangents and positions for planar face extraction
                var firstSpanEdge = spanEdges[0];
                var firstCurve = EntityManager.GetComponentData<Curve>(firstSpanEdge.EdgeEntity);
                float3 startPos = firstSpanEdge.IsReversed ? MathUtils.Position(firstCurve.m_Bezier, 1f) : MathUtils.Position(firstCurve.m_Bezier, 0f);
                float3 startTan = firstSpanEdge.IsReversed
                    ? -math.normalizesafe(MathUtils.Tangent(firstCurve.m_Bezier, 1f), new float3(0, 0, 1))
                    : math.normalizesafe(MathUtils.Tangent(firstCurve.m_Bezier, 0f), new float3(0, 0, 1));

                var lastSpanEdge = spanEdges[spanEdges.Count - 1];
                var lastCurve = EntityManager.GetComponentData<Curve>(lastSpanEdge.EdgeEntity);
                float3 endPos = lastSpanEdge.IsReversed ? MathUtils.Position(lastCurve.m_Bezier, 0f) : MathUtils.Position(lastCurve.m_Bezier, 1f);
                float3 endTan = lastSpanEdge.IsReversed
                    ? -math.normalizesafe(MathUtils.Tangent(lastCurve.m_Bezier, 0f), new float3(0, 0, 1))
                    : math.normalizesafe(MathUtils.Tangent(lastCurve.m_Bezier, 1f), new float3(0, 0, 1));

                bool isSideStreet = (corrLen < 160.0f);

                var blockSpan = new BlockSpan
                {
                    SpanId = spanIdCounter++,
                    Edges = spanEdges,
                    StartNode = currentStartNode,
                    EndNode = currentEndNode,
                    StartDegree = startDegree,
                    EndDegree = endDegree,
                    IsDeadEnd = isDeadEnd,
                    DeadEndBranchLength = isDeadEnd ? totalLength : 0f,
                    TotalLength = totalLength,
                    MidPosition = midPos,
                    MidTangent = midTan,
                    MidEdge = midEdge,
                    MidT = midT,
                    HubEntity = nearestHub,
                    CorridorIndex = corrIdx,
                    CorridorLength = corrLen,
                    IsSuppressed = false,
                    IsSideStreet = isSideStreet,
                    StartPosition = startPos,
                    EndPosition = endPos,
                    StartTangent = startTan,
                    EndTangent = endTan,
                    SpanOrderInCorridor = 0,
                    CorridorForwardTangent = midTan
                };

                blockSpans.Add(blockSpan);
            }

            // Post-process corridors to assign sequential SpanOrderInCorridor and CorridorForwardTangent
            var edgeToSpan = new Dictionary<Entity, BlockSpan>();
            for (int s = 0; s < blockSpans.Count; s++)
            {
                var span = blockSpans[s];
                for (int e = 0; e < span.Edges.Count; e++)
                {
                    edgeToSpan[span.Edges[e].EdgeEntity] = span;
                }
            }

            for (int c = 0; c < corridors.Count; c++)
            {
                var corr = corridors[c];
                var visitedSpansInCorr = new HashSet<int>();
                int order = 0;

                for (int s = 0; s < corr.Segments.Count; s++)
                {
                    var seg = corr.Segments[s];
                    if (edgeToSpan.TryGetValue(seg.RoadEntity, out BlockSpan span))
                    {
                        if (visitedSpansInCorr.Contains(span.SpanId))
                            continue;

                        visitedSpansInCorr.Add(span.SpanId);
                        span.SpanOrderInCorridor = order++;

                        // Compute tangent aligned with corridor forward direction
                        if (EntityManager.HasComponent<Curve>(seg.RoadEntity))
                        {
                            var curve = EntityManager.GetComponentData<Curve>(seg.RoadEntity);
                            float3 segTan = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 0.5f), new float3(0, 0, 1));
                            if (seg.IsReversed)
                                segTan = -segTan;

                            span.CorridorForwardTangent = segTan;
                        }
                    }
                }
            }

            for (int s = 0; s < blockSpans.Count; s++)
            {
                if (math.lengthsq(blockSpans[s].CorridorForwardTangent) < 0.001f)
                {
                    blockSpans[s].CorridorForwardTangent = blockSpans[s].MidTangent;
                    blockSpans[s].SpanOrderInCorridor = 0;
                }
            }

            // Propagate dead-end status along branching cul-de-sacs (stems leading only to dead ends)
            bool deadEndPropagated = true;
            int pass = 0;
            while (deadEndPropagated && pass < 8)
            {
                deadEndPropagated = false;
                pass++;

                var nodeSpanMap = new Dictionary<Entity, List<BlockSpan>>();
                for (int s = 0; s < blockSpans.Count; s++)
                {
                    var sp = blockSpans[s];
                    if (sp.StartNode != Entity.Null)
                    {
                        if (!nodeSpanMap.TryGetValue(sp.StartNode, out var list))
                        {
                            list = new List<BlockSpan>();
                            nodeSpanMap[sp.StartNode] = list;
                        }
                        list.Add(sp);
                    }
                    if (sp.EndNode != Entity.Null)
                    {
                        if (!nodeSpanMap.TryGetValue(sp.EndNode, out var list))
                        {
                            list = new List<BlockSpan>();
                            nodeSpanMap[sp.EndNode] = list;
                        }
                        list.Add(sp);
                    }
                }

                foreach (var kvp in nodeSpanMap)
                {
                    var conns = kvp.Value;
                    if (conns.Count < 2) continue;

                    int nonDeadEndCount = 0;
                    BlockSpan candidateStem = null;
                    float maxDeadEndChildBranch = 0f;
                    for (int c = 0; c < conns.Count; c++)
                    {
                        if (!conns[c].IsDeadEnd)
                        {
                            nonDeadEndCount++;
                            candidateStem = conns[c];
                        }
                        else
                        {
                            maxDeadEndChildBranch = math.max(maxDeadEndChildBranch, conns[c].DeadEndBranchLength);
                        }
                    }

                    if (nonDeadEndCount == 1 && candidateStem != null)
                    {
                        candidateStem.IsDeadEnd = true;
                        float combinedBranch = candidateStem.TotalLength + maxDeadEndChildBranch;
                        candidateStem.DeadEndBranchLength = math.max(candidateStem.DeadEndBranchLength, combinedBranch);

                        // Propagate total combined branch length to all connected dead-end children on this branch
                        for (int c = 0; c < conns.Count; c++)
                        {
                            if (conns[c] != candidateStem)
                            {
                                conns[c].DeadEndBranchLength = math.max(conns[c].DeadEndBranchLength, candidateStem.DeadEndBranchLength);
                            }
                        }
                        deadEndPropagated = true;
                    }
                }
            }

            // Flood-fill maximum branch length across all connected dead-end spans in each cul-de-sac system
            // so every span along a branching cul-de-sac shares the full branch distance to the main network
            var deadEndNodeSpanMap = new Dictionary<Entity, List<BlockSpan>>();
            for (int s = 0; s < blockSpans.Count; s++)
            {
                var sp = blockSpans[s];
                if (!sp.IsDeadEnd) continue;
                if (sp.StartNode != Entity.Null)
                {
                    if (!deadEndNodeSpanMap.TryGetValue(sp.StartNode, out var list))
                    {
                        list = new List<BlockSpan>();
                        deadEndNodeSpanMap[sp.StartNode] = list;
                    }
                    list.Add(sp);
                }
                if (sp.EndNode != Entity.Null)
                {
                    if (!deadEndNodeSpanMap.TryGetValue(sp.EndNode, out var list))
                    {
                        list = new List<BlockSpan>();
                        deadEndNodeSpanMap[sp.EndNode] = list;
                    }
                    list.Add(sp);
                }
            }

            bool branchLengthExpanded = true;
            int expandPass = 0;
            while (branchLengthExpanded && expandPass < 10)
            {
                branchLengthExpanded = false;
                expandPass++;
                foreach (var kvp in deadEndNodeSpanMap)
                {
                    var conns = kvp.Value;
                    float maxBranchInNode = 0f;
                    for (int c = 0; c < conns.Count; c++)
                    {
                        if (conns[c].DeadEndBranchLength > maxBranchInNode)
                            maxBranchInNode = conns[c].DeadEndBranchLength;
                    }

                    if (maxBranchInNode > 0f)
                    {
                        for (int c = 0; c < conns.Count; c++)
                        {
                            if (conns[c].DeadEndBranchLength < maxBranchInNode)
                            {
                                conns[c].DeadEndBranchLength = maxBranchInNode;
                                branchLengthExpanded = true;
                            }
                        }
                    }
                }
            }

            int deadEndSpanCount = 0;
            float maxBranchLength = 0f;
            for (int s = 0; s < blockSpans.Count; s++)
            {
                if (blockSpans[s].IsDeadEnd)
                {
                    deadEndSpanCount++;
                    maxBranchLength = math.max(maxBranchLength, blockSpans[s].DeadEndBranchLength);
                }
            }

            log.Info($"Block Spans Built: {blockSpans.Count} spans ({deadEndSpanCount} dead-end/cul-de-sac spans identified, longest branch {maxBranchLength:F1}m) from {_roadScanner.RoadSegments.Length} edges ({mergedDegree2Count} degree-2 pass-through splits merged)");
            return blockSpans;
        }

        private List<CityBlockFace> BuildCityBlockFaces(List<BlockSpan> blockSpans)
        {
            var faces = new List<CityBlockFace>();

            // Group outgoing half-edges by node
            var nodeToOutgoing = new Dictionary<Entity, List<NodeOutgoingHalfEdge>>();

            for (int i = 0; i < blockSpans.Count; i++)
            {
                var span = blockSpans[i];
                if (span.StartNode != Entity.Null)
                {
                    if (!nodeToOutgoing.ContainsKey(span.StartNode))
                        nodeToOutgoing[span.StartNode] = new List<NodeOutgoingHalfEdge>();

                    float angle = math.atan2(span.StartTangent.z, span.StartTangent.x);
                    nodeToOutgoing[span.StartNode].Add(new NodeOutgoingHalfEdge
                    {
                        HalfEdge = new DirectedSpanHalfEdge { SpanIndex = i, IsForward = true },
                        Angle = angle
                    });
                }

                if (span.EndNode != Entity.Null)
                {
                    if (!nodeToOutgoing.ContainsKey(span.EndNode))
                        nodeToOutgoing[span.EndNode] = new List<NodeOutgoingHalfEdge>();

                    float3 outTan = -span.EndTangent;
                    float angle = math.atan2(outTan.z, outTan.x);
                    nodeToOutgoing[span.EndNode].Add(new NodeOutgoingHalfEdge
                    {
                        HalfEdge = new DirectedSpanHalfEdge { SpanIndex = i, IsForward = false },
                        Angle = angle
                    });
                }
            }

            // Sort outgoing half-edges around each node in counter-clockwise order by angle
            foreach (var kvp in nodeToOutgoing)
            {
                kvp.Value.Sort((a, b) => a.Angle.CompareTo(b.Angle));
            }

            // Track visited directed half-edges
            var visitedHalfEdges = new HashSet<long>();

            long GetHalfEdgeKey(int spanIndex, bool isForward)
            {
                return ((long)spanIndex << 1) | (isForward ? 1L : 0L);
            }

            int faceIdCounter = 0;

            for (int i = 0; i < blockSpans.Count; i++)
            {
                for (int dir = 0; dir < 2; dir++)
                {
                    bool isForward = (dir == 0);
                    long startKey = GetHalfEdgeKey(i, isForward);
                    if (visitedHalfEdges.Contains(startKey))
                        continue;

                    var cycleHalfEdges = new List<DirectedSpanHalfEdge>();
                    var polygonPoints = new List<float2>();
                    var stepVisited = new HashSet<long>();

                    var currHalfEdge = new DirectedSpanHalfEdge { SpanIndex = i, IsForward = isForward };
                    bool cycleFound = false;

                    while (true)
                    {
                        long currKey = GetHalfEdgeKey(currHalfEdge.SpanIndex, currHalfEdge.IsForward);
                        if (stepVisited.Contains(currKey) || visitedHalfEdges.Contains(currKey))
                        {
                            if (currKey == startKey)
                                cycleFound = true;
                            break;
                        }

                        stepVisited.Add(currKey);
                        cycleHalfEdges.Add(currHalfEdge);

                        var span = blockSpans[currHalfEdge.SpanIndex];
                        Entity arrivalNode = currHalfEdge.IsForward ? span.EndNode : span.StartNode;

                        // Add sample points along span for exact polygon area and perimeter
                        if (currHalfEdge.IsForward)
                        {
                            polygonPoints.Add(new float2(span.StartPosition.x, span.StartPosition.z));
                            polygonPoints.Add(new float2(span.MidPosition.x, span.MidPosition.z));
                        }
                        else
                        {
                            polygonPoints.Add(new float2(span.EndPosition.x, span.EndPosition.z));
                            polygonPoints.Add(new float2(span.MidPosition.x, span.MidPosition.z));
                        }

                        if (arrivalNode == Entity.Null || !nodeToOutgoing.ContainsKey(arrivalNode))
                            break;

                        var outgoingList = nodeToOutgoing[arrivalNode];
                        if (outgoingList.Count == 0)
                            break;

                        // Find index of the reverse half-edge leaving arrivalNode
                        DirectedSpanHalfEdge reverseHalfEdge = new DirectedSpanHalfEdge
                        {
                            SpanIndex = currHalfEdge.SpanIndex,
                            IsForward = !currHalfEdge.IsForward
                        };

                        int revIdx = -1;
                        for (int o = 0; o < outgoingList.Count; o++)
                        {
                            if (outgoingList[o].HalfEdge.SpanIndex == reverseHalfEdge.SpanIndex &&
                                outgoingList[o].HalfEdge.IsForward == reverseHalfEdge.IsForward)
                            {
                                revIdx = o;
                                break;
                            }
                        }

                        if (revIdx < 0)
                            break;

                        // Cyclic next in counter-clockwise order
                        int nextIdx = (revIdx + 1) % outgoingList.Count;
                        currHalfEdge = outgoingList[nextIdx].HalfEdge;
                    }

                    if (cycleFound)
                    {
                        visitedHalfEdges.UnionWith(stepVisited);

                        if (cycleHalfEdges.Count >= 3 && polygonPoints.Count >= 3)
                        {
                            // Calculate signed 2D polygon area
                            float signedArea = 0f;
                            float perimeter = 0f;
                            float2 centroidSum = float2.zero;

                            int numPts = polygonPoints.Count;
                            for (int p = 0; p < numPts; p++)
                            {
                                var p1 = polygonPoints[p];
                                var p2 = polygonPoints[(p + 1) % numPts];

                                float cross = (p1.x * p2.y) - (p2.x * p1.y);
                                signedArea += cross;
                                perimeter += math.distance(p1, p2);
                                centroidSum += (p1 + p2) * cross;
                            }

                            signedArea *= 0.5f;
                            float absArea = math.abs(signedArea);

                            // Absolute area within valid block dimensions
                            if (absArea >= MIN_BLOCK_AREA && absArea <= MAX_BLOCK_AREA && perimeter > 0f)
                            {
                                float thicknessRatio = absArea / perimeter;
                                if (thicknessRatio >= MIN_BLOCK_THICKNESS_RATIO)
                                {
                                    float2 centroid = float2.zero;
                                    if (absArea > 0.001f && math.abs(signedArea) > 0.001f)
                                    {
                                        centroid = centroidSum / (6.0f * signedArea);
                                    }

                                    var face = new CityBlockFace
                                    {
                                        FaceId = faceIdCounter++,
                                        Area = absArea,
                                        Perimeter = perimeter,
                                        Centroid = centroid,
                                        IsServed = false
                                    };

                                    for (int c = 0; c < cycleHalfEdges.Count; c++)
                                    {
                                        int sIdx = cycleHalfEdges[c].SpanIndex;
                                        if (!face.SpanIndices.Contains(sIdx))
                                            face.SpanIndices.Add(sIdx);
                                    }

                                    faces.Add(face);
                                }
                            }
                        }
                    }
                }
            }

            log.Info($"City Block Faces Enumerated: {faces.Count} enclosed building blocks discovered across the network");
            return faces;
        }

        public void UpdateDiscoveredPrefabs()
        {
            FindBusStopPrefabs(out _, out _);
            UpdateDiscoveredBusVehicles();
            RefreshTicketPriceConfig();
        }

        private string GetPrefabName(Entity e)
        {
            if (_prefabSystem != null)
            {
                if (_prefabSystem.TryGetPrefab<PrefabBase>(e, out var pBase) && pBase != null)
                    return pBase.name ?? "";
                return _prefabSystem.GetPrefabName(e) ?? "";
            }
            return "";
        }

        private string GetPrefabIcon(Entity e)
        {
            if (_prefabSystem != null)
            {
                if (_prefabSystem.TryGetPrefab<PrefabBase>(e, out var pBase) && pBase != null)
                {
                    if (pBase.TryGet<UIObject>(out var uiObj) && uiObj != null && !string.IsNullOrEmpty(uiObj.m_Icon))
                    {
                        return uiObj.m_Icon;
                    }
                }
            }
            return "Media/Game/Icons/BusStop.svg";
        }

        private bool FindBusStopPrefabs(out List<Entity> candidatePrefabs, out Entity defaultPrefab)
        {
            candidatePrefabs = new List<Entity>();
            defaultPrefab = Entity.Null;

            if (_busStopPrefabQuery.IsEmptyIgnoreFilter)
                return false;

            var entities = _busStopPrefabQuery.ToEntityArray(Allocator.Temp);
            var stopDataArray = _busStopPrefabQuery.ToComponentDataArray<TransportStopData>(Allocator.Temp);

            var allValidPrefabs = new List<Entity>();
            var nameToEntity = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
            var discovered = new List<string>();

            for (int i = 0; i < entities.Length; i++)
            {
                var e = entities[i];
                if (EntityManager.HasComponent<Game.Prefabs.OutsideConnectionData>(e))
                    continue;

                var stopData = stopDataArray[i];

                if (stopData.m_TransportType == TransportType.Bus && stopData.m_PassengerTransport)
                {
                    string pName = GetPrefabName(e);
                    if (string.IsNullOrEmpty(pName))
                        continue;

                    if (pName.IndexOf("Outside Connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("OutsideConnection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Placeholder", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Integrated", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Platform", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Subway", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pName.IndexOf("Train", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }

                    allValidPrefabs.Add(e);

                    if (!discovered.Contains(pName))
                        discovered.Add(pName);

                    string pIcon = GetPrefabIcon(e);
                    Setting.DiscoveredStopPrefabIcons[pName] = pIcon;

                    if (!nameToEntity.ContainsKey(pName))
                    {
                        nameToEntity[pName] = e;
                    }
                }
            }

            entities.Dispose();
            stopDataArray.Dispose();

            if (discovered.Count > 0)
            {
                bool changed = false;
                if (Setting.DiscoveredStopPrefabNames.Count != discovered.Count)
                {
                    changed = true;
                }
                else
                {
                    for (int i = 0; i < discovered.Count; i++)
                    {
                        if (Setting.DiscoveredStopPrefabNames[i] != discovered[i])
                        {
                            changed = true;
                            break;
                        }
                    }
                }

                if (changed)
                {
                    Setting.DiscoveredStopPrefabNames.Clear();
                    Setting.DiscoveredStopPrefabNames.AddRange(discovered);
                    Setting.DiscoveredStopPrefabVersion++;
                    AutoBusLinesUISystem.Instance?.UpdateStopPrefabOptions();
                    log.Info($"Discovered {discovered.Count} exact Bus Stop Prefab models in the game: {string.Join(", ", discovered)}");
                }
            }

            if (allValidPrefabs.Count == 0)
                return false;

            defaultPrefab = allValidPrefabs[0];

            string selectedModel = Mod.setting != null ? Mod.setting.SelectedStopPrefab : "";
            if (string.IsNullOrEmpty(selectedModel) || selectedModel.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                candidatePrefabs.AddRange(allValidPrefabs);
            }
            else if (selectedModel.Equals("Curbside", StringComparison.OrdinalIgnoreCase))
            {
                candidatePrefabs.Clear();
                for (int i = 0; i < allValidPrefabs.Count; i++)
                {
                    if (IsBusStopSign(allValidPrefabs[i]))
                        candidatePrefabs.Add(allValidPrefabs[i]);
                }
                if (candidatePrefabs.Count == 0 && allValidPrefabs.Count > 0)
                    candidatePrefabs.AddRange(allValidPrefabs);

                defaultPrefab = candidatePrefabs.Count > 0 ? candidatePrefabs[0] : allValidPrefabs[0];
                log.Info($"Active Bus Stop Prefab Pool: Curbside Mode ({candidatePrefabs.Count} curbside stop pole sign prefabs)");
                return true;
            }
            else if (selectedModel.Equals("Signs", StringComparison.OrdinalIgnoreCase) || selectedModel.Equals("SignsOnly", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < allValidPrefabs.Count; i++)
                {
                    if (IsBusStopSign(allValidPrefabs[i]))
                        candidatePrefabs.Add(allValidPrefabs[i]);
                }
                if (candidatePrefabs.Count == 0)
                    candidatePrefabs.AddRange(allValidPrefabs);
            }
            else if (selectedModel.Equals("Shelters", StringComparison.OrdinalIgnoreCase) || selectedModel.Equals("SheltersOnly", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < allValidPrefabs.Count; i++)
                {
                    if (!IsBusStopSign(allValidPrefabs[i]))
                        candidatePrefabs.Add(allValidPrefabs[i]);
                }
                if (candidatePrefabs.Count == 0)
                    candidatePrefabs.AddRange(allValidPrefabs);
            }
            else
            {
                var selectedNames = selectedModel.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                var matched = new HashSet<Entity>();
                for (int i = 0; i < selectedNames.Length; i++)
                {
                    string trimmed = selectedNames[i].Trim();
                    if (nameToEntity.TryGetValue(trimmed, out Entity match) && match != Entity.Null)
                    {
                        if (matched.Add(match))
                        {
                            candidatePrefabs.Add(match);
                        }
                    }
                }

                if (candidatePrefabs.Count == 0)
                {
                    // Reset stale/missing saved model names to "All" so UI and placement stay aligned
                    candidatePrefabs.AddRange(allValidPrefabs);
                    if (Mod.setting != null)
                    {
                        Mod.setting.SelectedStopPrefab = "All";
                        Mod.setting.Apply();
                        selectedModel = "All";
                        AutoBusLinesUISystem.Instance?.SyncStopPrefabSelection("All");
                    }
                }
            }

            log.Info($"Active Bus Stop Prefab Pool: {candidatePrefabs.Count} prefabs available for placement (Selected Models: '{selectedModel}')");
            return true;
        }

        private int CountConnectedRoadEdges(Entity node)
        {
            if (node == Entity.Null || !EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.ConnectedEdge>(node))
                return 0;

            var connected = EntityManager.GetBuffer<Game.Net.ConnectedEdge>(node, true);
            int count = 0;
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edgeEnt = connected[i].m_Edge;
                if (edgeEnt == Entity.Null ||
                    !EntityManager.Exists(edgeEnt) ||
                    EntityManager.HasComponent<Deleted>(edgeEnt) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(edgeEnt) ||
                    !EntityManager.HasComponent<Game.Net.Road>(edgeEnt))
                {
                    continue;
                }
                count++;
            }
            return count;
        }

        public List<PlacedStop> DiscoverExistingBusStops(out Dictionary<Entity, List<PlacedStop>> existingStopsByRoad, bool healErroneousOwner = false)
        {
            existingStopsByRoad = new Dictionary<Entity, List<PlacedStop>>();
            var allExistingStops = new List<PlacedStop>();

            if (_existingBusStopQuery.IsEmptyIgnoreFilter)
                return allExistingStops;

            var existingStopEntities = _existingBusStopQuery.ToEntityArray(Allocator.Temp);
            var existingStopPrefabRefs = _existingBusStopQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp);
            var existingStopTransforms = _existingBusStopQuery.ToComponentDataArray<Game.Objects.Transform>(Allocator.Temp);

            for (int i = 0; i < existingStopEntities.Length; i++)
            {
                var stopEntity = existingStopEntities[i];
                if (!EntityManager.Exists(stopEntity) ||
                    EntityManager.HasComponent<Deleted>(stopEntity) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(stopEntity))
                    continue;

                var prefabEntity = existingStopPrefabRefs[i].m_Prefab;

                if (EntityManager.HasComponent<Game.Objects.OutsideConnection>(stopEntity) ||
                    EntityManager.HasComponent<Game.Net.OutsideConnection>(stopEntity) ||
                    EntityManager.HasComponent<Game.Prefabs.OutsideConnectionData>(prefabEntity))
                {
                    continue;
                }

                string pName = GetPrefabName(prefabEntity);
                if (!string.IsNullOrEmpty(pName) && (
                    pName.IndexOf("Outside Connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pName.IndexOf("OutsideConnection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    pName.IndexOf("Placeholder", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    continue;
                }

                if (!EntityManager.HasComponent<TransportStopData>(prefabEntity))
                    continue;

                var stopData = EntityManager.GetComponentData<TransportStopData>(prefabEntity);
                if (stopData.m_TransportType != TransportType.Bus || !stopData.m_PassengerTransport)
                    continue;

                // Station platform bays are handled separately as hub anchors
                if (_depotFinder != null && _depotFinder.StationPlatformStops.Contains(stopEntity))
                    continue;

                var transform = existingStopTransforms[i];
                float3 stopPos = transform.m_Position;
                float3 stopForward = math.mul(transform.m_Rotation, new float3(0, 0, 1));

                Entity attachedRoad = Entity.Null;
                if (EntityManager.HasComponent<Attached>(stopEntity))
                {
                    attachedRoad = EntityManager.GetComponentData<Attached>(stopEntity).m_Parent;
                }
                else if (EntityManager.HasComponent<Game.Common.Owner>(stopEntity))
                {
                    attachedRoad = EntityManager.GetComponentData<Game.Common.Owner>(stopEntity).m_Owner;
                }

                float discoveredRoadT = 0.5f;
                // If attached to a road with a Curve, derive true road travel forward tangent
                if (attachedRoad != Entity.Null && EntityManager.HasComponent<Curve>(attachedRoad))
                {
                    var roadCurve = EntityManager.GetComponentData<Curve>(attachedRoad);
                    if (EntityManager.HasComponent<Attached>(stopEntity))
                    {
                        discoveredRoadT = EntityManager.GetComponentData<Attached>(stopEntity).m_CurvePosition;
                    }
                    else
                    {
                        MathUtils.Distance(roadCurve.m_Bezier.xz, stopPos.xz, out discoveredRoadT);
                    }
                    discoveredRoadT = math.clamp(discoveredRoadT, 0f, 1f);

                    float3 roadTangent = MathUtils.Tangent(roadCurve.m_Bezier, discoveredRoadT);
                    float3 roadForward = math.normalizesafe(new float3(roadTangent.x, 0f, roadTangent.z));

                    bool isLeftHandTraffic = false;
                    var cityConfig = World.GetExistingSystemManaged<Game.City.CityConfigurationSystem>();
                    if (cityConfig != null)
                    {
                        isLeftHandTraffic = cityConfig.leftHandTraffic;
                    }

                    if (IsOneWayRoad(attachedRoad, out bool oneWayFwd))
                    {
                        stopForward = oneWayFwd ? roadForward : -roadForward;
                    }
                    else
                    {
                        float3 roadPosOnCurve = MathUtils.Position(roadCurve.m_Bezier, discoveredRoadT);
                        float3 offset = stopPos - roadPosOnCurve;
                        float3 rightNorm = new float3(roadForward.z, 0f, -roadForward.x);
                        bool isOnRightSide = math.dot(offset, rightNorm) >= 0f;

                        // In RHT: right side travels in roadForward, left side travels in -roadForward
                        // In LHT: left side travels in roadForward, right side travels in -roadForward
                        if (isLeftHandTraffic)
                        {
                            stopForward = isOnRightSide ? -roadForward : roadForward;
                        }
                        else
                        {
                            stopForward = isOnRightSide ? roadForward : -roadForward;
                        }
                    }
                }

                // If a roadside stop erroneously has Owner(road), strip it only during mutating build/placement passes
                if (healErroneousOwner && EntityManager.HasComponent<Game.Common.Owner>(stopEntity))
                {
                    var owner = EntityManager.GetComponentData<Game.Common.Owner>(stopEntity).m_Owner;
                    if (owner != Entity.Null && EntityManager.HasComponent<Game.Net.Edge>(owner))
                    {
                        EntityManager.RemoveComponent<Game.Common.Owner>(stopEntity);
                        log.Info($"Healed roadside bus stop {stopEntity.Index}: removed erroneous Owner component to restore interactivity.");
                    }
                }

                // Determine nearest Hub
                Entity nearestHub = Entity.Null;
                float minHubDist = float.MaxValue;

                if (_depotFinder != null)
                {
                    for (int h = 0; h < _depotFinder.AllHubs.Length; h++)
                    {
                        var hub = _depotFinder.AllHubs[h];
                        float d = math.distance(stopPos, hub.Position);
                        if (hub.IsStation) d *= 0.85f;
                        if (d < minHubDist)
                        {
                            minHubDist = d;
                            nearestHub = hub.HubEntity;
                        }
                    }
                }

                var placed = new PlacedStop
                {
                    StopEntity = stopEntity,
                    Position = stopPos,
                    Forward = stopForward,
                    RoadEntity = attachedRoad,
                    HubEntity = nearestHub,
                    RoadT = discoveredRoadT,
                    PrefabEntity = prefabEntity,
                    IsPreExisting = true,
                    IsStationBay = false
                };

                allExistingStops.Add(placed);

                if (attachedRoad != Entity.Null)
                {
                    if (!existingStopsByRoad.ContainsKey(attachedRoad))
                        existingStopsByRoad[attachedRoad] = new List<PlacedStop>();
                    existingStopsByRoad[attachedRoad].Add(placed);
                }
            }

            existingStopEntities.Dispose();
            existingStopPrefabRefs.Dispose();
            existingStopTransforms.Dispose();

            return allExistingStops;
        }

        private void PlaceStopsForSpan(
            BlockSpan span,
            float effectiveSpacing,
            bool touchesBridge,
            float minCollisionSpacing,
            bool planOnly,
            List<float3> exclusionPositions,
            Dictionary<Entity, List<PlacedStop>> existingStopsByRoad,
            CommittedStopIndex committedStops,
            List<Entity> candidatePrefabs,
            Dictionary<Entity, int> placementCounts,
            ref Unity.Mathematics.Random rng,
            ref int totalStopsPlaced,
            ref int existingStopsReused,
            List<PlacedStop> allGlobalStops,
            Action<Entity, PlacedStop> onNewStopPlaced = null)
        {
            if (TryFindExistingStopOnSpan(span, existingStopsByRoad, out PlacedStop reusedStop))
            {
                reusedStop.CorridorIndex = span.CorridorIndex;
                reusedStop.SpanOrderInCorridor = span.SpanOrderInCorridor;
                reusedStop.IsOutbound = (math.dot(reusedStop.Forward, span.CorridorForwardTangent) >= 0f);
                allGlobalStops?.Add(reusedStop);
                existingStopsReused++;
                committedStops.Add(new CommittedStopInfo
                {
                    Position = reusedStop.Position,
                    Forward = reusedStop.Forward,
                    RoadEntity = reusedStop.RoadEntity,
                    CorridorIndex = span.CorridorIndex,
                    SpanId = span.SpanId
                });

                if (span.TotalLength <= effectiveSpacing * 1.6f)
                    return;
            }

            int stopsToPlace = math.max(1, (int)math.round(span.TotalLength / effectiveSpacing));
            if (touchesBridge && span.TotalLength >= 350f)
                stopsToPlace = math.min(stopsToPlace, 2);

            for (int i = 0; i < stopsToPlace; i++)
            {
                Entity roadEdge;
                float edgeT;
                float3 roadPos;
                float3 roadTan;

                if (stopsToPlace == 1)
                {
                    roadEdge = span.MidEdge;
                    edgeT = span.MidT;
                    roadPos = span.MidPosition;
                    roadTan = span.MidTangent;

                    if (EntityManager.HasComponent<Curve>(roadEdge))
                    {
                        var midCurve = EntityManager.GetComponentData<Curve>(roadEdge);
                        if (MathUtils.Length(midCurve.m_Bezier) < 14.0f && span.Edges.Count > 1)
                        {
                            float maxLen = 0f;
                            for (int e = 0; e < span.Edges.Count; e++)
                            {
                                var cand = span.Edges[e].EdgeEntity;
                                if (cand != Entity.Null && EntityManager.HasComponent<Curve>(cand) && !IsElevatedOrBridge(cand))
                                {
                                    var candCurve = EntityManager.GetComponentData<Curve>(cand);
                                    float candLen = MathUtils.Length(candCurve.m_Bezier);
                                    if (candLen > maxLen)
                                    {
                                        maxLen = candLen;
                                        roadEdge = cand;
                                        edgeT = 0.5f;
                                        roadPos = MathUtils.Position(candCurve.m_Bezier, 0.5f);
                                        float3 cTan = MathUtils.Tangent(candCurve.m_Bezier, 0.5f);
                                        if (span.Edges[e].IsReversed) cTan = -cTan;
                                        roadTan = math.normalizesafe(cTan, new float3(0, 0, 1));
                                    }
                                }
                            }
                        }
                    }

                    if (IsElevatedOrBridge(roadEdge))
                    {
                        bool foundAlternative = false;
                        for (int e = 0; e < span.Edges.Count; e++)
                        {
                            var candEdge = span.Edges[e].EdgeEntity;
                            if (!IsElevatedOrBridge(candEdge) && EntityManager.HasComponent<Curve>(candEdge))
                            {
                                var candCurve = EntityManager.GetComponentData<Curve>(candEdge);
                                roadEdge = candEdge;
                                edgeT = 0.5f;
                                roadPos = MathUtils.Position(candCurve.m_Bezier, 0.5f);
                                float3 cTan = MathUtils.Tangent(candCurve.m_Bezier, 0.5f);
                                if (span.Edges[e].IsReversed) cTan = -cTan;
                                roadTan = math.normalizesafe(cTan, new float3(0, 0, 1));
                                foundAlternative = true;
                                break;
                            }
                        }
                        if (!foundAlternative)
                            continue;
                    }
                }
                else
                {
                    float targetDist = (i + 1.0f) / (stopsToPlace + 1.0f) * span.TotalLength;
                    if (!TryGetSpanPointAtDistance(span, targetDist, out roadEdge, out edgeT, out roadPos, out roadTan))
                        continue;

                    if (IsElevatedOrBridge(roadEdge))
                        continue;
                }

                bool ptNearHub = false;
                for (int ep = 0; ep < exclusionPositions.Count; ep++)
                {
                    if (math.distance(roadPos, exclusionPositions[ep]) < HUB_EXCLUSION_RADIUS)
                    {
                        ptNearHub = true;
                        break;
                    }
                }
                if (ptNearHub)
                    continue;

                float3 forwardTan = (math.lengthsq(span.CorridorForwardTangent) > 0.001f) ? span.CorridorForwardTangent : roadTan;
                int order = span.SpanOrderInCorridor + i;
                float3 candidateDir = ComputeStopForwardDirection(span, roadEdge, edgeT, forwardTan, order, out _, out _);

                if (IsTooCloseToCommittedStop(roadPos, candidateDir, span, effectiveSpacing, minCollisionSpacing, committedStops))
                    continue;

                int globalIndex = (allGlobalStops != null) ? allGlobalStops.Count : totalStopsPlaced;
                if (TryPlaceAlternatingKerbStop(span, roadEdge, edgeT, roadPos, forwardTan,
                                                order,
                                                committedStops, candidatePrefabs, ref rng,
                                                minCollisionSpacing, effectiveSpacing, planOnly, globalIndex,
                                                out PlacedStop placedStop, placementCounts))
                {
                    allGlobalStops?.Add(placedStop);
                    totalStopsPlaced++;
                    onNewStopPlaced?.Invoke(roadEdge, placedStop);
                }
            }
        }

        public (int placed, int reused, string districtName) PlaceStopsOnly(
            Entity districtFilter,
            string stopModel,
            StopDensityMode densityMode,
            int targetSpacing)
        {
            _districtBoundsCache.Clear();
            if (_depotFinder == null) _depotFinder = World.GetOrCreateSystemManaged<DepotFinderSystem>();
            if (_roadScanner == null) _roadScanner = World.GetOrCreateSystemManaged<RoadNetworkScanner>();
            _depotFinder?.ScanNow();
            _roadScanner?.ScanNow();

            string districtName = ModLocalization.Status("AllCity", "All City");
            if (districtFilter != Entity.Null && EntityManager.Exists(districtFilter))
            {
                districtName = _nameSystem?.GetRenderedLabelName(districtFilter);
                if (string.IsNullOrWhiteSpace(districtName))
                    districtName = ModLocalization.Status("DistrictFallback", "District {0}", districtFilter.Index);
            }

            if (!FindBusStopPrefabs(out List<Entity> candidatePrefabs, out Entity defaultPrefab))
            {
                log.Warn("PlaceStopsOnly: No valid bus stop prefabs found.");
                return (0, 0, districtName);
            }

            // Filter candidate prefabs to chosen models if specified
            if (!string.IsNullOrEmpty(stopModel) && !stopModel.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                var selectedNames = stopModel.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                var specific = new List<Entity>();
                for (int i = 0; i < candidatePrefabs.Count; i++)
                {
                    string name = GetPrefabName(candidatePrefabs[i]);
                    for (int j = 0; j < selectedNames.Length; j++)
                    {
                        if (string.Equals(name, selectedNames[j].Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            if (!specific.Contains(candidatePrefabs[i]))
                                specific.Add(candidatePrefabs[i]);
                            break;
                        }
                    }
                }
                if (specific.Count > 0)
                {
                    candidatePrefabs = specific;
                }
            }

            // Calculate effective spacing based on density (matching Setting presets)
            float effectiveSpacing = targetSpacing > 0 ? math.clamp(targetSpacing, 60, 1000) : 200f;
            switch (densityMode)
            {
                case StopDensityMode.Ultra:
                    effectiveSpacing = 75f;
                    break;
                case StopDensityMode.Dense:
                    effectiveSpacing = 120f;
                    break;
                case StopDensityMode.Balanced:
                    effectiveSpacing = 200f;
                    break;
                case StopDensityMode.Low:
                    effectiveSpacing = 350f;
                    break;
                case StopDensityMode.Custom:
                    effectiveSpacing = math.clamp(targetSpacing, 60, 1000);
                    break;
            }

            var corridors = BuildCorridors();
            var blockSpans = BuildBlockSpans(corridors);

            // Filter spans by district if active
            if (districtFilter != Entity.Null)
            {
                var districtSpans = new List<BlockSpan>();
                for (int s = 0; s < blockSpans.Count; s++)
                {
                    var span = blockSpans[s];
                    if (IsSpanInDistrict(span, districtFilter))
                    {
                        districtSpans.Add(span);
                    }
                }
                blockSpans = districtSpans;
            }

            log.Info($"[PlaceStopsOnly] Target District: '{districtName}', Matching Spans: {blockSpans.Count}, Effective Spacing: {effectiveSpacing:F0}m, Model: '{stopModel}'");

            var allExistingStops = DiscoverExistingBusStops(out var existingStopsByRoad, healErroneousOwner: true);
            var committedStops = new CommittedStopIndex();

            for (int e = 0; e < allExistingStops.Count; e++)
            {
                committedStops.Add(new CommittedStopInfo
                {
                    Position = allExistingStops[e].Position,
                    Forward = allExistingStops[e].Forward,
                    RoadEntity = allExistingStops[e].RoadEntity,
                    CorridorIndex = allExistingStops[e].CorridorIndex,
                    SpanId = -1
                });
            }

            var exclusionPositions = new List<float3>();
            if (_depotFinder != null && _depotFinder.AllHubs.IsCreated)
            {
                for (int h = 0; h < _depotFinder.AllHubs.Length; h++)
                    exclusionPositions.Add(_depotFinder.AllHubs[h].Position);
            }

            bool excludeDeadEnds = Mod.setting != null && Mod.setting.ExcludeDeadEnds;
            float deadEndThreshold = Mod.setting != null ? (float)Mod.setting.DeadEndDistanceThreshold : 300f;
            float minSpanLength = math.max(45.0f, effectiveSpacing * 0.25f);
            uint seed = unchecked((uint)Environment.TickCount) | 1u;
            var rng = new Unity.Mathematics.Random(seed);

            int totalStopsPlaced = 0;
            int existingReused = 0;
            var placedPrefabEntities = new List<Entity>();
            var placementCounts = new Dictionary<Entity, int>();
            _deferredPlaceStopsRoads = new HashSet<Entity>();
            try
            {
                for (int s = 0; s < blockSpans.Count; s++)
                {
                    var span = blockSpans[s];
                    if (span.TotalLength < minSpanLength)
                        continue;

                    if (excludeDeadEnds && span.IsDeadEnd)
                    {
                        float effectiveLength = math.max(span.DeadEndBranchLength, span.TotalLength);
                        if (effectiveLength < deadEndThreshold)
                            continue;
                    }

                    bool isNearHub = false;
                    for (int ep = 0; ep < exclusionPositions.Count; ep++)
                    {
                        if (math.distance(span.MidPosition, exclusionPositions[ep]) < HUB_EXCLUSION_RADIUS)
                        {
                            isNearHub = true;
                            break;
                        }
                    }
                    if (isNearHub)
                        continue;

                    float placeOnlyMinCollision = math.clamp(effectiveSpacing * 0.40f, 45f, 160f);
                    PlaceStopsForSpan(
                        span,
                        effectiveSpacing,
                        touchesBridge: false,
                        minCollisionSpacing: placeOnlyMinCollision,
                        planOnly: false,
                        exclusionPositions,
                        existingStopsByRoad,
                        committedStops,
                        candidatePrefabs,
                        placementCounts,
                        ref rng,
                        ref totalStopsPlaced,
                        ref existingReused,
                        allGlobalStops: null,
                        onNewStopPlaced: (edgeEntity, placedStop) =>
                        {
                            if (!existingStopsByRoad.TryGetValue(edgeEntity, out var list))
                            {
                                list = new List<PlacedStop>();
                                existingStopsByRoad[edgeEntity] = list;
                            }
                            list.Add(placedStop);
                            placedPrefabEntities.Add(placedStop.PrefabEntity);
                        });
                }
            }
            finally
            {
                var roadsToUpdate = _deferredPlaceStopsRoads;
                _deferredPlaceStopsRoads = null;
                if (roadsToUpdate != null && roadsToUpdate.Count > 0)
                    MarkRoadsUpdatedWithNodes(roadsToUpdate);
            }

            log.Info($"[PlaceStopsOnly] Finished placing {totalStopsPlaced} roadside bus stops in '{districtName}' ({existingReused} pre-existing stops preserved). Placed models: {FormatPlacedStopPrefabBreakdown(placedPrefabEntities)}.");
            return (totalStopsPlaced, existingReused, districtName);
        }

        public (int deletedCount, string districtName) ClearUnusedStops(Entity districtFilter)
        {
            _districtBoundsCache.Clear();
            string districtName = ModLocalization.Status("AllCity", "All City");
            if (districtFilter != Entity.Null && EntityManager.Exists(districtFilter))
            {
                districtName = _nameSystem?.GetRenderedLabelName(districtFilter);
                if (string.IsNullOrWhiteSpace(districtName))
                    districtName = ModLocalization.Status("DistrictFallback", "District {0}", districtFilter.Index);
            }

            var plannedStopEntities = new HashSet<Entity>();
            if (_activePlan != null)
            {
                for (int r = 0; r < _activePlan.Count; r++)
                {
                    var route = _activePlan[r];
                    if (route?.Stops == null) continue;
                    for (int s = 0; s < route.Stops.Count; s++)
                    {
                        var st = route.Stops[s];
                        if (st != null && st.InternalStop.StopEntity != Entity.Null)
                            plannedStopEntities.Add(st.InternalStop.StopEntity);
                    }
                }
            }
            if (_plannedTours != null)
            {
                for (int t = 0; t < _plannedTours.Count; t++)
                {
                    var tour = _plannedTours[t];
                    if (tour == null) continue;
                    for (int s = 0; s < tour.Count; s++)
                    {
                        if (tour[s].StopEntity != Entity.Null)
                            plannedStopEntities.Add(tour[s].StopEntity);
                    }
                }
            }
            if (_virtualToRealEntityMap != null)
            {
                foreach (var realStop in _virtualToRealEntityMap.Values)
                {
                    if (realStop != Entity.Null)
                        plannedStopEntities.Add(realStop);
                }
            }

            var stopQuery = GetEntityQuery(
                ComponentType.ReadOnly<Game.Routes.TransportStop>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>()
            );

            var stopsToDelete = new List<PendingStopDeletion>();
            using (var stops = stopQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < stops.Length; i++)
                {
                    var stopEntity = stops[i];
                    if (!EntityManager.Exists(stopEntity) ||
                        EntityManager.HasComponent<Deleted>(stopEntity) ||
                        EntityManager.HasComponent<Game.Tools.Temp>(stopEntity) ||
                        plannedStopEntities.Contains(stopEntity))
                        continue;

                    // Only delete roadside passenger bus stops; never touch tram/train/taxi/ship/air stops
                    if (!EntityManager.HasComponent<Game.Routes.BusStop>(stopEntity) ||
                        !EntityManager.HasComponent<PrefabRef>(stopEntity))
                        continue;

                    Entity stopPrefab = EntityManager.GetComponentData<PrefabRef>(stopEntity).m_Prefab;
                    if (stopPrefab == Entity.Null || !EntityManager.HasComponent<TransportStopData>(stopPrefab))
                        continue;

                    var stopData = EntityManager.GetComponentData<TransportStopData>(stopPrefab);
                    if (stopData.m_TransportType != TransportType.Bus || !stopData.m_PassengerTransport)
                        continue;

                    // Skip permanent stations or depots
                    if (EntityManager.HasComponent<Game.Buildings.TransportStation>(stopEntity) ||
                        EntityManager.HasComponent<Game.Buildings.TransportDepot>(stopEntity))
                        continue;

                    // Skip platform bays owned by a station/depot
                    if (EntityManager.HasComponent<Game.Common.Owner>(stopEntity))
                    {
                        var owner = EntityManager.GetComponentData<Game.Common.Owner>(stopEntity).m_Owner;
                        if (owner != Entity.Null && (EntityManager.HasComponent<Game.Buildings.TransportStation>(owner) ||
                                                     EntityManager.HasComponent<Game.Buildings.TransportDepot>(owner)))
                            continue;
                    }

                    Entity attachedRoad = Entity.Null;
                    if (EntityManager.HasComponent<Game.Objects.Attached>(stopEntity))
                    {
                        attachedRoad = EntityManager.GetComponentData<Game.Objects.Attached>(stopEntity).m_Parent;
                    }
                    else if (EntityManager.HasComponent<Game.Common.Owner>(stopEntity))
                    {
                        attachedRoad = EntityManager.GetComponentData<Game.Common.Owner>(stopEntity).m_Owner;
                    }

                    // Check district membership if filtered
                    if (districtFilter != Entity.Null)
                    {
                        bool inDist = false;
                        if (EntityManager.HasComponent<CurrentDistrict>(stopEntity))
                        {
                            inDist = (EntityManager.GetComponentData<CurrentDistrict>(stopEntity).m_District == districtFilter);
                        }
                        if (!inDist && attachedRoad != Entity.Null)
                        {
                            inDist = IsRoadInDistrict(attachedRoad, districtFilter);
                        }
                        if (!inDist && EntityManager.HasComponent<Game.Objects.Transform>(stopEntity))
                        {
                            var tr = EntityManager.GetComponentData<Game.Objects.Transform>(stopEntity);
                            inDist = IsPointInDistrict(districtFilter, tr.m_Position);
                        }
                        if (!inDist)
                        {
                            continue;
                        }
                    }

                    // Check if this stop has any active, connected transit routes
                    if (EntityManager.HasBuffer<ConnectedRoute>(stopEntity))
                    {
                        var routes = EntityManager.GetBuffer<ConnectedRoute>(stopEntity);
                        bool hasActiveRoute = false;
                        for (int r = 0; r < routes.Length; r++)
                        {
                            var wp = routes[r].m_Waypoint;
                            if (wp != Entity.Null && EntityManager.Exists(wp) && !EntityManager.HasComponent<Deleted>(wp))
                            {
                                hasActiveRoute = true;
                                break;
                            }
                        }
                        if (hasActiveRoute)
                        {
                            continue; // In use!
                        }
                    }

                    stopsToDelete.Add(new PendingStopDeletion
                    {
                        StopEntity = stopEntity,
                        RoadEntity = attachedRoad
                    });
                }
            }

            if (stopsToDelete.Count > 24)
            {
                BeginStagedStopDeletion(
                    stopsToDelete,
                    clearDeadEndIcons: false,
                    isClearUnused: true,
                    districtName: districtName);
                return (-stopsToDelete.Count, districtName);
            }

            int deletedCount = 0;
            var updatedRoads = new HashSet<Entity>();
            for (int i = 0; i < stopsToDelete.Count; i++)
            {
                DeleteStopAndDetachFromRoad(stopsToDelete[i], updatedRoads);
                deletedCount++;
            }

            if (updatedRoads.Count > 0)
                MarkRoadsUpdatedWithNodes(updatedRoads);

            log.Info($"[ClearUnusedStops] Removed {deletedCount} unused roadside bus stops in '{districtName}'.");
            return (deletedCount, districtName);
        }
    }
}
