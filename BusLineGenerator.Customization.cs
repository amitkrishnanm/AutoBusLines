using System;
using System.Collections.Generic;
using Colossal.Entities;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Policies;
using Game.Prefabs;
using Game.Routes;
using Game.SceneFlow;
using Game.UI;
using Game.UI.InGame;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace AutoBusLines
{
    public partial class BusLineGenerator
    {
        /// <summary>
        /// Refreshes ticket price slider bounds and default from <see cref="UITransportConfigurationPrefab"/>.
        /// </summary>
        public bool RefreshTicketPriceConfig()
        {
            if (TryGetTicketPricePolicy(out _, out int policyMin, out int maxPrice, out int defaultPrice))
            {
                Setting.TicketPriceMin = 0;
                Setting.TicketPriceMax = maxPrice;
                Setting.TicketPriceGameDefault = defaultPrice;
                AutoBusLinesUISystem.Instance?.UpdateTicketPriceConfig(0, maxPrice, defaultPrice);
                return true;
            }
            return false;
        }

        private bool TryGetTicketPricePolicy(out Entity policyEntity, out int minPrice, out int maxPrice, out int defaultPrice)
        {
            policyEntity = Entity.Null;
            minPrice = 0;
            maxPrice = 50;
            defaultPrice = 8;

            if (_transportConfigQuery.IsEmptyIgnoreFilter || _prefabSystem == null)
                return false;

            try
            {
                var configPrefab = _prefabSystem.GetSingletonPrefab<UITransportConfigurationPrefab>(_transportConfigQuery);
                if (configPrefab == null || configPrefab.m_TicketPricePolicy == null)
                    return false;

                policyEntity = _prefabSystem.GetEntity(configPrefab.m_TicketPricePolicy);
                if (policyEntity == Entity.Null || !EntityManager.Exists(policyEntity))
                    return false;

                if (EntityManager.HasComponent<PolicySliderData>(policyEntity))
                {
                    var sliderData = EntityManager.GetComponentData<PolicySliderData>(policyEntity);
                    minPrice = Mathf.RoundToInt(sliderData.m_Range.min);
                    maxPrice = math.max(1, Mathf.RoundToInt(sliderData.m_Range.max));
                    defaultPrice = math.clamp(Mathf.RoundToInt(sliderData.m_Default), 0, maxPrice);
                }
                return true;
            }
            catch (Exception ex)
            {
                log.Warn($"TryGetTicketPricePolicy failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Discovers all unlocked passenger bus vehicle prefabs (vanilla + custom/articulated mods)
        /// matching the city's Bus Line <see cref="SizeClass"/> and pushes options to the UI.
        /// </summary>
        public void UpdateDiscoveredBusVehicles()
        {
            FindBusVehiclePrefabs(out _);
        }

        private void GetCityBusDepotEnergySupport(out bool hasBusDepots, out EnergyTypes supportedEnergyTypes)
        {
            hasBusDepots = false;
            supportedEnergyTypes = EnergyTypes.None;

            var depotQuery = GetEntityQuery(
                ComponentType.ReadOnly<Game.Buildings.TransportDepot>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            using var depots = depotQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < depots.Length; i++)
            {
                Entity depot = depots[i];
                if (!EntityManager.TryGetComponent<PrefabRef>(depot, out var prefabRef))
                    continue;

                EntityManager.TryGetComponent<TransportDepotData>(prefabRef.m_Prefab, out var depotData);
                if (EntityManager.TryGetBuffer<InstalledUpgrade>(depot, true, out var upgrades))
                {
                    UpgradeUtils.CombineStats(EntityManager, ref depotData, upgrades);
                }

                if (depotData.m_TransportType == TransportType.Bus)
                {
                    hasBusDepots = true;
                    supportedEnergyTypes |= depotData.m_EnergyTypes;
                }
            }
        }

        private bool FindBusVehiclePrefabs(out Dictionary<string, Entity> nameToEntity)
        {
            nameToEntity = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);

            if (_busVehiclePrefabQuery.IsEmptyIgnoreFilter)
                return false;

            SizeClass targetSizeClass = SizeClass.Large;
            if (FindBusLinePrefab(out Entity linePrefab, out _) && EntityManager.HasComponent<TransportLineData>(linePrefab))
            {
                targetSizeClass = EntityManager.GetComponentData<TransportLineData>(linePrefab).m_SizeClass;
            }

            GetCityBusDepotEnergySupport(out bool hasBusDepots, out EnergyTypes supportedEnergyTypes);

            var entities = _busVehiclePrefabQuery.ToEntityArray(Allocator.Temp);
            var discovered = new List<Setting.BusVehicleOptionInfo>();
            var activeDict = GameManager.instance?.localizationManager?.activeDictionary;

            try
            {
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity e = entities[i];
                    if (!EntityManager.HasComponent<PublicTransportVehicleData>(e) || !EntityManager.HasComponent<CarData>(e))
                        continue;

                    var ptData = EntityManager.GetComponentData<PublicTransportVehicleData>(e);
                    if (ptData.m_TransportType != TransportType.Bus ||
                        (ptData.m_PurposeMask & PublicTransportPurpose.TransportLine) == 0)
                    {
                        continue;
                    }

                    var carData = EntityManager.GetComponentData<CarData>(e);
                    if (carData.m_SizeClass != targetSizeClass)
                        continue;

                    string pName = GetPrefabName(e);
                    if (string.IsNullOrEmpty(pName))
                        continue;

                    bool isSupported = !hasBusDepots ||
                        carData.m_EnergyType == EnergyTypes.None ||
                        (carData.m_EnergyType & supportedEnergyTypes) != 0;

                    if (isSupported && !nameToEntity.ContainsKey(pName))
                    {
                        nameToEntity[pName] = e;
                    }
                    else if (discovered.Exists(d => string.Equals(d.Name, pName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    int capacity = math.max(0, ptData.m_PassengerCapacity);
                    if (EntityManager.TryGetBuffer<VehicleCarriageElement>(e, true, out var carriages))
                    {
                        for (int c = 0; c < carriages.Length; c++)
                        {
                            var carriage = carriages[c];
                            if (carriage.m_Prefab != Entity.Null &&
                                EntityManager.TryGetComponent<PublicTransportVehicleData>(carriage.m_Prefab, out var carriagePt))
                            {
                                capacity += math.max(0, carriagePt.m_PassengerCapacity) * math.max(1, carriage.m_Count.x);
                            }
                        }
                    }

                    string title = pName;
                    if (activeDict != null && activeDict.TryGetValue($"Assets.NAME[{pName}]", out string locTitle) && !string.IsNullOrWhiteSpace(locTitle))
                    {
                        title = locTitle;
                    }

                    string icon = "Media/Game/Icons/Bus.svg";
                    if (_prefabSystem != null && _prefabSystem.TryGetPrefab<PrefabBase>(e, out var prefabBase) && prefabBase != null)
                    {
                        icon = ImageSystem.GetThumbnail(prefabBase) ?? "Media/Game/Icons/Bus.svg";
                    }

                    discovered.Add(new Setting.BusVehicleOptionInfo
                    {
                        Name = pName,
                        Title = title,
                        Icon = icon,
                        Capacity = capacity,
                        IsElectric = (carData.m_EnergyType & EnergyTypes.Electricity) != 0,
                        IsSupported = isSupported
                    });
                }
            }
            finally
            {
                entities.Dispose();
            }

            discovered.Sort((a, b) =>
            {
                int capCmp = a.Capacity.CompareTo(b.Capacity);
                return capCmp != 0 ? capCmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });

            if (HasVehicleListChanged(Setting.DiscoveredBusVehicles, discovered))
            {
                Setting.DiscoveredBusVehicles.Clear();
                Setting.DiscoveredBusVehicles.AddRange(discovered);
                Setting.DiscoveredBusVehicleVersion++;
                AutoBusLinesUISystem.Instance?.UpdateBusVehicleOptions();
                log.Info($"Discovered {discovered.Count} bus vehicle models for selection.");
            }

            return discovered.Count > 0;
        }

        private static bool HasVehicleListChanged(List<Setting.BusVehicleOptionInfo> existing, List<Setting.BusVehicleOptionInfo> updated)
        {
            if (existing.Count != updated.Count)
                return true;

            for (int i = 0; i < existing.Count; i++)
            {
                if (existing[i].Name != updated[i].Name ||
                    existing[i].Title != updated[i].Title ||
                    existing[i].Icon != updated[i].Icon ||
                    existing[i].Capacity != updated[i].Capacity ||
                    existing[i].IsElectric != updated[i].IsElectric ||
                    existing[i].IsSupported != updated[i].IsSupported)
                {
                    return true;
                }
            }
            return false;
        }

        private List<Entity> ResolveSelectedVehicleEntities(string vehicleSelection, Dictionary<string, Entity> nameToEntity)
        {
            var resolved = new List<Entity>();
            if (string.IsNullOrWhiteSpace(vehicleSelection) ||
                vehicleSelection.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                return resolved;
            }

            string[] names = vehicleSelection.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < names.Length; i++)
            {
                string trimmed = names[i].Trim();
                if (nameToEntity.TryGetValue(trimmed, out Entity vehEntity) &&
                    vehEntity != Entity.Null &&
                    !resolved.Contains(vehEntity))
                {
                    resolved.Add(vehEntity);
                }
            }
            return resolved;
        }

        private void SetRouteVehicleModels(Entity routeEntity, List<Entity> selectedVehicles)
        {
            if (!EntityManager.HasBuffer<VehicleModel>(routeEntity))
                return;

            var buffer = EntityManager.GetBuffer<VehicleModel>(routeEntity);
            buffer.Clear();

            for (int i = 0; i < selectedVehicles.Count; i++)
            {
                buffer.Add(new VehicleModel
                {
                    m_PrimaryPrefab = selectedVehicles[i],
                    m_SecondaryPrefab = Entity.Null
                });
            }
        }

        private void ApplyTicketPricePolicyToRoute(Entity routeEntity, Entity policyEntity, int price, int minPrice, int maxPrice)
        {
            if (policyEntity == Entity.Null || !EntityManager.HasBuffer<Policy>(routeEntity))
                return;

            _policiesUISystem ??= World.GetOrCreateSystemManaged<PoliciesUISystem>();
            bool active = price > 0;
            float adjustment = math.clamp(price, minPrice, maxPrice);
            _policiesUISystem?.SetPolicy(routeEntity, policyEntity, active, adjustment);
        }

        /// <summary>
        /// Queues configured vehicle models (applied on the frame after <see cref="Created"/>
        /// clears so <c>Game.Routes.InitializeSystem</c> does not overwrite them) and applies
        /// the configured ticket price to a newly created bus line entity.
        /// </summary>
        private void ApplyConfiguredDefaultsToNewRoute(Entity routeEntity)
        {
            if (Mod.setting == null || routeEntity == Entity.Null || !EntityManager.Exists(routeEntity))
                return;

            string vehicleSel = Mod.setting.SelectedBusVehicles;
            if (!string.IsNullOrWhiteSpace(vehicleSel) &&
                !vehicleSel.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                _pendingVehicleModelRoutes.Add(routeEntity);
            }

            int configuredPrice = math.max(0, Mod.setting.DefaultTicketPrice);
            if (TryGetTicketPricePolicy(out Entity policyEntity, out int policyMin, out int maxPrice, out _))
            {
                ApplyTicketPricePolicyToRoute(routeEntity, policyEntity, configuredPrice, policyMin, maxPrice);
            }
        }

        /// <summary>
        /// Applies configured <see cref="VehicleModel"/> selections to newly created routes once
        /// <c>Game.Routes.InitializeSystem</c> has finished and removed <see cref="Created"/>.
        /// </summary>
        private void FlushPendingVehicleModelAssignments()
        {
            if (_pendingVehicleModelRoutes.Count == 0 || Mod.setting == null)
                return;

            string vehicleSel = Mod.setting.SelectedBusVehicles;
            if (string.IsNullOrWhiteSpace(vehicleSel) ||
                vehicleSel.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                _pendingVehicleModelRoutes.Clear();
                return;
            }

            if (!FindBusVehiclePrefabs(out var nameToEntity))
                return;

            var selectedEntities = ResolveSelectedVehicleEntities(vehicleSel, nameToEntity);
            if (selectedEntities.Count == 0)
            {
                _pendingVehicleModelRoutes.Clear();
                return;
            }

            int appliedCount = 0;
            for (int i = _pendingVehicleModelRoutes.Count - 1; i >= 0; i--)
            {
                Entity routeEntity = _pendingVehicleModelRoutes[i];
                if (routeEntity == Entity.Null ||
                    !EntityManager.Exists(routeEntity) ||
                    EntityManager.HasComponent<Deleted>(routeEntity))
                {
                    _pendingVehicleModelRoutes.RemoveAt(i);
                    continue;
                }

                // Wait until Game.Routes.InitializeSystem clears Created on this entity
                if (EntityManager.HasComponent<Created>(routeEntity))
                    continue;

                SetRouteVehicleModels(routeEntity, selectedEntities);
                _pendingVehicleModelRoutes.RemoveAt(i);
                appliedCount++;
            }

            if (appliedCount > 0)
            {
                log.Info($"Applied selected bus type '{vehicleSel}' to {appliedCount} newly created bus line(s).");
            }
        }

        /// <summary>
        /// Bulk-applies bus vehicle model selection to all existing passenger bus lines (city-wide or district-scoped).
        /// </summary>
        public (int updatedCount, string districtName) ApplyBusTypeToExistingLines(Entity districtFilter, string vehicleSelection)
        {
            _districtBoundsCache.Clear();
            string districtName = GetDistrictDisplayName(districtFilter);
            var selectedVehicles = new List<Entity>();

            if (!string.IsNullOrWhiteSpace(vehicleSelection) &&
                !vehicleSelection.Equals("Default", StringComparison.OrdinalIgnoreCase))
            {
                FindBusVehiclePrefabs(out var nameToEntity);
                selectedVehicles = ResolveSelectedVehicleEntities(vehicleSelection, nameToEntity);
                if (selectedVehicles.Count == 0)
                {
                    log.Warn($"ApplyBusTypeToExistingLines: None of '{vehicleSelection}' matched depot-supported bus prefabs.");
                    return (-1, districtName);
                }
            }

            int updated = ForEachMatchingExistingBusLine(districtFilter, lineEntity =>
            {
                SetRouteVehicleModels(lineEntity, selectedVehicles);
            });

            log.Info($"[ApplyBusTypeToExistingLines] Updated vehicle models ('{vehicleSelection}') on {updated} bus line(s) in '{districtName}'.");
            return (updated, districtName);
        }

        /// <summary>
        /// Bulk-applies a ticket price policy to all existing passenger bus lines (city-wide or district-scoped)
        /// without disturbing running buses.
        /// </summary>
        public (int updatedCount, string districtName) ApplyTicketPriceToExistingLines(Entity districtFilter, int ticketPrice)
        {
            _districtBoundsCache.Clear();
            string districtName = GetDistrictDisplayName(districtFilter);
            if (!TryGetTicketPricePolicy(out Entity policyEntity, out int minPrice, out int maxPrice, out int gameDefault))
            {
                log.Warn("ApplyTicketPriceToExistingLines: Ticket price policy entity not available.");
                return (0, districtName);
            }

            int targetPrice = math.clamp(ticketPrice < 0 ? gameDefault : ticketPrice, 0, maxPrice);
            int updated = ForEachMatchingExistingBusLine(districtFilter, lineEntity =>
            {
                ApplyTicketPricePolicyToRoute(lineEntity, policyEntity, targetPrice, minPrice, maxPrice);
            });

            log.Info($"[ApplyTicketPriceToExistingLines] Applied ticket price {targetPrice} on {updated} bus line(s) in '{districtName}'.");
            return (updated, districtName);
        }

        private string GetDistrictDisplayName(Entity districtFilter)
        {
            if (districtFilter == Entity.Null || !EntityManager.Exists(districtFilter))
                return ModLocalization.Status("AllCity", "All City");

            _nameSystem ??= World.GetOrCreateSystemManaged<Game.UI.NameSystem>();
            string rendered = _nameSystem?.GetRenderedLabelName(districtFilter);
            if (!string.IsNullOrWhiteSpace(rendered))
                return rendered;

            return ModLocalization.Status("DistrictFallback", "District {0}", districtFilter.Index);
        }

        private int ForEachMatchingExistingBusLine(Entity districtFilter, Action<Entity> action)
        {
            var lineQuery = GetEntityQuery(
                ComponentType.ReadOnly<Game.Routes.TransportLine>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            int updated = 0;
            using (var lines = lineQuery.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    Entity lineEntity = lines[i];
                    if (!EntityManager.Exists(lineEntity) || EntityManager.HasComponent<Deleted>(lineEntity))
                        continue;

                    if (!EntityManager.HasComponent<PrefabRef>(lineEntity))
                        continue;

                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(lineEntity).m_Prefab;
                    if (!EntityManager.HasComponent<TransportLineData>(prefab))
                        continue;

                    var lineData = EntityManager.GetComponentData<TransportLineData>(prefab);
                    if (lineData.m_TransportType != TransportType.Bus || !lineData.m_PassengerTransport)
                        continue;

                    if (districtFilter != Entity.Null && !IsBusLineInDistrict(lineEntity, districtFilter))
                        continue;

                    action(lineEntity);
                    updated++;
                }
            }
            return updated;
        }

        private bool IsBusLineInDistrict(Entity lineEntity, Entity districtFilter)
        {
            if (districtFilter == Entity.Null)
                return true;

            if (!EntityManager.HasBuffer<RouteWaypoint>(lineEntity))
                return false;

            var waypoints = EntityManager.GetBuffer<RouteWaypoint>(lineEntity);
            for (int i = 0; i < waypoints.Length; i++)
            {
                Entity wp = waypoints[i].m_Waypoint;
                if (wp == Entity.Null || !EntityManager.Exists(wp))
                    continue;

                if (EntityManager.HasComponent<Connected>(wp))
                {
                    Entity stopEntity = EntityManager.GetComponentData<Connected>(wp).m_Connected;
                    if (stopEntity != Entity.Null && EntityManager.Exists(stopEntity))
                    {
                        if (EntityManager.HasComponent<CurrentDistrict>(stopEntity) &&
                            EntityManager.GetComponentData<CurrentDistrict>(stopEntity).m_District == districtFilter)
                        {
                            return true;
                        }

                        if (EntityManager.HasComponent<Attached>(stopEntity))
                        {
                            Entity parent = EntityManager.GetComponentData<Attached>(stopEntity).m_Parent;
                            if (parent != Entity.Null && IsRoadInDistrict(parent, districtFilter))
                                return true;
                        }

                        if (EntityManager.HasComponent<Game.Objects.Transform>(stopEntity) &&
                            IsPointInDistrict(districtFilter, EntityManager.GetComponentData<Game.Objects.Transform>(stopEntity).m_Position))
                        {
                            return true;
                        }
                    }
                }

                if (EntityManager.HasComponent<Game.Routes.Position>(wp) &&
                    IsPointInDistrict(districtFilter, EntityManager.GetComponentData<Game.Routes.Position>(wp).m_Position))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
