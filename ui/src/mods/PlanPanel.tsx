import React, { useState, useMemo, useEffect, useRef } from "react";
import { bindValue, trigger, useValue } from "cs2/api";
import { Button, Icon, Scrollable, Tooltip, ConfirmationDialog, Portal } from "cs2/ui";
import { Checkbox } from "./components/Checkbox";
import { getBusStopModelInfo, BUS_STOP_MODELS } from "./busStopModels";
import { useTranslation } from "./useTranslation";
import styles from "./PlanPanel.module.scss";

interface PlannedStop {
    index: number;
    virtualId: number;
    name: string;
    posX: number;
    posY: number;
    posZ: number;
    isStationBay: boolean;
    isPreExisting: boolean;
    enabled: boolean;
}

interface PlannedRoute {
    id: number;
    name: string;
    color: string;
    lengthKm: number;
    enabled: boolean;
    stops: PlannedStop[];
}

interface PlanPanelProps {
    onClose: () => void;
}

interface StopModelOption {
    name: string;
    icon: string;
}

interface BusVehicleOption {
    name: string;
    title: string;
    icon: string;
    capacity: number;
    isElectric: boolean;
    isSupported: boolean;
}

interface NetworkStatsSummary {
    ExistingLineCount: number;
    ExistingStopCount: number;
    BusDepotCount: number;
    BrokenLineCount: number;
    Issues: number;
}

interface DiagnosticItem {
    Kind: string;
    EdgeEntityIndex: number;
    X: number;
    Y: number;
    Z: number;
    Title: string;
    Detail: string;
    LengthMeters: number;
}

interface NetworkHealthSummary {
    RoadEdgeCount: number;
    DrivableEdgeCount: number;
    IslandCount: number;
    ReachableIslandCount: number;
    DisconnectedIslandCount: number;
    BusDepotCount: number;
    BusStationCount: number;
    OneWayTrapCount: number;
    BrokenLineCount: number;
    ExistingStopCount: number;
    ExistingLineCount: number;
    Issues: number;
    CanPlan: boolean;
    PrimaryWarning: string;
    Diagnostics: DiagnosticItem[];
}

const planStatusBinding = bindValue<string>("autoBusLines", "planStatus", "idle");
const planJsonBinding = bindValue<string>("autoBusLines", "planJson", "[]");
const statusMessageBinding = bindValue<string>("autoBusLines", "statusMessage", "");
const planSeedBinding = bindValue<number>("autoBusLines", "planSeed", 0);
const lineColorModeBinding = bindValue<string>("autoBusLines", "lineColorMode", "perStation");
const buildProgressBinding = bindValue<number>("autoBusLines", "buildProgress", 0);

// Settings bindings
const enablePlanModeBinding = bindValue<boolean>("autoBusLines", "enablePlanMode", true);
const connectTransitHubsBinding = bindValue<boolean>("autoBusLines", "connectTransitHubs", false);
const excludeDeadEndsBinding = bindValue<boolean>("autoBusLines", "excludeDeadEnds", false);
const preserveBikeLanesBinding = bindValue<boolean>("autoBusLines", "preserveBikeLanesAtBusStops", false);
const deadEndThresholdBinding = bindValue<number>("autoBusLines", "deadEndDistanceThreshold", 300);
const minStopsBinding = bindValue<number>("autoBusLines", "minStopsPerLine", 6);
const maxStopsBinding = bindValue<number>("autoBusLines", "maxStopsPerLine", 18);
const maxRouteLengthBinding = bindValue<number>("autoBusLines", "maxRouteLength", 15000);
const stopDensityBinding = bindValue<string>("autoBusLines", "stopDensity", "Balanced");
const targetSpacingBinding = bindValue<number>("autoBusLines", "targetStopSpacing", 200);
const selectedPrefabBinding = bindValue<string>("autoBusLines", "selectedStopPrefab", "All");
const prefabOptionsBinding = bindValue<string>("autoBusLines", "stopPrefabOptions", "[]");
const selectedBusVehiclesBinding = bindValue<string>("autoBusLines", "selectedBusVehicles", "Default");
const busVehicleOptionsBinding = bindValue<string>("autoBusLines", "busVehicleOptions", "[]");
const defaultTicketPriceBinding = bindValue<number>("autoBusLines", "defaultTicketPrice", 8);
const ticketPriceMaxBinding = bindValue<number>("autoBusLines", "ticketPriceMax", 50);
const customizationStatusBinding = bindValue<string>("autoBusLines", "customizationStatus", "");
const modVersionBinding = bindValue<string>("autoBusLines", "modVersion", "2.1.8");
const networkStatsJsonBinding = bindValue<string>("autoBusLines", "networkStatsJson", "{}");
const diagnosticsJsonBinding = bindValue<string>("autoBusLines", "diagnosticsJson", "{}");
const highlightDiagBinding = bindValue<boolean>("autoBusLines", "highlightDiagnostics", true);

// District & Stops-only bindings
const districtsListBinding = bindValue<string>("autoBusLines", "districtsList", "[]");
const selectedDistrictBinding = bindValue<number>("autoBusLines", "selectedDistrict", 0);
const stopsOnlyStatusBinding = bindValue<string>("autoBusLines", "stopsOnlyStatus", "");

type TabMode = "lines" | "stops" | "settings";

interface DistrictOption {
    id: number;
    name: string;
}

interface ErrorBoundaryProps {
    children: React.ReactNode;
    errorTitle?: string;
    retryLabel?: string;
}

interface ErrorBoundaryState {
    hasError: boolean;
    errorText: string;
}

class ErrorBoundary extends React.Component<ErrorBoundaryProps, ErrorBoundaryState> {
    constructor(props: ErrorBoundaryProps) {
        super(props);
        this.state = { hasError: false, errorText: "" };
    }

    static getDerivedStateFromError(error: any): ErrorBoundaryState {
        return { hasError: true, errorText: String(error?.message || error) };
    }

    componentDidCatch(error: any, errorInfo: any) {
        console.error("AutoBusLines ErrorBoundary caught error:", error, errorInfo);
    }

    render() {
        if (this.state.hasError) {
            return (
                <div style={{ padding: "16rem", color: "#feb2b2" }}>
                    <div style={{ fontWeight: 700, fontSize: "14rem", marginBottom: "8rem" }}>
                        {this.props.errorTitle || "UI Render Error"}
                    </div>
                    <div style={{ fontSize: "11rem", color: "#e2e8f0" }}>{this.state.errorText}</div>
                    <button
                        type="button"
                        style={{
                            marginTop: "12rem",
                            padding: "6rem 12rem",
                            background: "#2b6cb0",
                            color: "#fff",
                            border: "none",
                            borderRadius: "4rem",
                            cursor: "pointer"
                        }}
                        onClick={() => this.setState({ hasError: false, errorText: "" })}
                    >
                        {this.props.retryLabel || "Retry"}
                    </button>
                </div>
            );
        }
        return this.props.children;
    }
}

interface ToggleSwitchProps {
    checked: boolean;
    onChange: (val: boolean) => void;
}

const ToggleSwitch: React.FC<ToggleSwitchProps> = ({ checked, onChange }) => (
    <button
        type="button"
        className={`${styles.toggleBtn} ${checked ? styles.toggleBtnOn : ""}`}
        onClick={() => onChange(!checked)}
    >
        {checked ? "ON" : "OFF"}
    </button>
);

interface SliderInputProps {
    value: number;
    min: number;
    max: number;
    step: number;
    unit: string;
    multiplier?: number;
    onChange: (val: number) => void;
}

const SliderInput: React.FC<SliderInputProps> = ({
    value,
    min,
    max,
    step,
    unit,
    multiplier = 1,
    onChange
}) => {
    const displayValue = multiplier !== 1 ? (value * multiplier).toFixed(1) : String(value);
    const [textValue, setTextValue] = useState<string>(displayValue);
    const [isFocused, setIsFocused] = useState(false);

    useEffect(() => {
        if (!isFocused) {
            setTextValue(multiplier !== 1 ? (value * multiplier).toFixed(1) : String(value));
        }
    }, [value, isFocused, multiplier]);

    const dragCleanupRef = useRef<(() => void) | null>(null);
    useEffect(() => () => {
        dragCleanupRef.current?.();
    }, []);

    const percentage = Math.max(0, Math.min(100, ((value - min) / (max - min)) * 100));

    const handleTrackMouseDown = (e: React.MouseEvent<HTMLDivElement>) => {
        dragCleanupRef.current?.();
        const track = e.currentTarget.getBoundingClientRect();
        const updateFromPos = (clientX: number) => {
            const ratio = Math.max(0, Math.min(1, (clientX - track.left) / track.width));
            const raw = min + ratio * (max - min);
            const stepped = Math.round(raw / step) * step;
            const clamped = Math.max(min, Math.min(max, stepped));
            onChange(clamped);
        };

        updateFromPos(e.clientX);

        const onMouseMove = (ev: MouseEvent) => {
            updateFromPos(ev.clientX);
        };

        const cleanup = () => {
            window.removeEventListener("mousemove", onMouseMove);
            window.removeEventListener("mouseup", onMouseUp);
            dragCleanupRef.current = null;
        };

        const onMouseUp = () => {
            cleanup();
        };

        dragCleanupRef.current = cleanup;
        window.addEventListener("mousemove", onMouseMove);
        window.addEventListener("mouseup", onMouseUp);
    };

    const handleInputCommit = () => {
        setIsFocused(false);
        const num = parseFloat(textValue);
        if (!isNaN(num)) {
            const actualVal = multiplier !== 1 ? num / multiplier : num;
            const stepped = Math.round(actualVal / step) * step;
            const clamped = Math.max(min, Math.min(max, stepped));
            onChange(clamped);
            setTextValue(multiplier !== 1 ? (clamped * multiplier).toFixed(1) : String(clamped));
        } else {
            setTextValue(displayValue);
        }
    };

    return (
        <div className={styles.sliderControlContainer}>
            <button
                type="button"
                className={styles.stepBtn}
                onClick={() => onChange(Math.max(min, value - step))}
            >
                -
            </button>
            <div className={styles.sliderTrack} onMouseDown={handleTrackMouseDown}>
                <div className={styles.sliderFill} style={{ width: `${percentage}%` }} />
                <div className={styles.sliderThumb} style={{ left: `${percentage}%` }} />
            </div>
            <button
                type="button"
                className={styles.stepBtn}
                onClick={() => onChange(Math.min(max, value + step))}
            >
                +
            </button>
            <div className={styles.sliderInputBox}>
                <input
                    type="text"
                    className={styles.numericTextInput}
                    value={textValue}
                    onFocus={() => setIsFocused(true)}
                    onChange={(e) => setTextValue(e.target.value)}
                    onBlur={handleInputCommit}
                    onKeyDown={(e) => {
                        if (e.key === "Enter") handleInputCommit();
                    }}
                />
                <span className={styles.unitLabel}>{unit}</span>
            </div>
        </div>
    );
};

interface DistrictDropdownProps {
    selectedId: number;
    districts: DistrictOption[];
    onSelect: (id: number) => void;
}

const DistrictDropdown: React.FC<DistrictDropdownProps> = ({ selectedId, districts, onSelect }) => {
    const t = useTranslation();
    const [isOpen, setIsOpen] = useState(false);
    const toggleRef = useRef<HTMLButtonElement>(null);
    const [menuPos, setMenuPos] = useState<{
        left: number;
        width: number;
        maxHeight: number;
        top?: number;
        bottom?: number;
    } | null>(null);

    const validList = Array.isArray(districts) && districts.length > 0 ? districts : [{ id: 0, name: t("District.AllCity", "All City") }];
    const current = validList.find(d => d && d.id === selectedId) || validList[0];

    const handleToggle = (e: React.MouseEvent) => {
        e.stopPropagation();
        if (isOpen) {
            setIsOpen(false);
            return;
        }

        trigger("autoBusLines", "refreshDistricts");

        const rect = toggleRef.current?.getBoundingClientRect();
        if (rect) {
            const spaceBelow = window.innerHeight - rect.bottom - 12;
            const spaceAbove = rect.top - 12;
            const openDown = spaceBelow >= 160 || spaceBelow >= spaceAbove;
            const maxHeight = Math.min(260, Math.max(100, openDown ? spaceBelow : spaceAbove));

            setMenuPos({
                left: rect.left,
                width: Math.max(rect.width, 170),
                maxHeight,
                ...(openDown
                    ? { top: rect.bottom + 4 }
                    : { bottom: window.innerHeight - rect.top + 4 })
            });
        }
        setIsOpen(true);
    };

    return (
        <div className={styles.dropdownContainer}>
            <button
                ref={toggleRef}
                type="button"
                className={styles.dropdownToggle}
                onClick={handleToggle}
            >
                <span className={styles.dropdownValue}>{current ? current.name : t("District.AllCity", "All City")}</span>
                <Icon
                    src="Media/Glyphs/FilledArrowRight.svg"
                    className={`${styles.dropdownArrow} ${isOpen ? styles.dropdownArrowOpen : ""}`}
                    tinted={true}
                />
            </button>
            {isOpen && (
                <Portal>
                    <div
                        className={styles.dropdownBackdrop}
                        onClick={(e) => {
                            e.stopPropagation();
                            setIsOpen(false);
                        }}
                    />
                    <div
                        className={styles.dropdownMenu}
                        style={menuPos ? {
                            left: `${menuPos.left}px`,
                            width: `${menuPos.width}px`,
                            maxHeight: `${menuPos.maxHeight}px`,
                            ...(menuPos.top !== undefined ? { top: `${menuPos.top}px` } : { bottom: `${menuPos.bottom}px` })
                        } : undefined}
                        onClick={(e) => e.stopPropagation()}
                    >
                        <Scrollable
                            vertical
                            trackVisibility="scrollable"
                            className={styles.dropdownScrollable}
                            style={menuPos ? { maxHeight: `${Math.max(80, menuPos.maxHeight - 8)}px` } : undefined}
                        >
                            <div className={styles.dropdownList}>
                                {validList.map(d => (
                                    <button
                                        key={d.id}
                                        type="button"
                                        className={`${styles.dropdownItem} ${d.id === selectedId ? styles.dropdownItemActive : ""}`}
                                        onClick={(e) => {
                                            e.stopPropagation();
                                            onSelect(d.id);
                                            setIsOpen(false);
                                        }}
                                    >
                                        <span className={styles.dropdownItemLabel}>{d.name}</span>
                                        {d.id === selectedId && (
                                            <Icon src="Media/Glyphs/Checkmark.svg" className={styles.dropdownCheckIcon} tinted={true} />
                                        )}
                                    </button>
                                ))}
                            </div>
                        </Scrollable>
                    </div>
                </Portal>
            )}
        </div>
    );
};

export const PlanPanel: React.FC<PlanPanelProps> = ({ onClose }) => {
    const t = useTranslation();
    const planStatus = useValue(planStatusBinding);
    const planJson = useValue(planJsonBinding);
    const statusMessage = useValue(statusMessageBinding);
    const planSeed = useValue(planSeedBinding);
    const lineColorMode = useValue(lineColorModeBinding);
    const buildProgress = useValue(buildProgressBinding);

    // Settings values
    const enablePlanMode = useValue(enablePlanModeBinding);
    const connectTransitHubs = useValue(connectTransitHubsBinding);
    const excludeDeadEnds = useValue(excludeDeadEndsBinding);
    const deadEndThreshold = useValue(deadEndThresholdBinding);
    const minStops = useValue(minStopsBinding);
    const maxStops = useValue(maxStopsBinding);
    const maxRouteLength = useValue(maxRouteLengthBinding);
    const stopDensity = useValue(stopDensityBinding);
    const targetSpacing = useValue(targetSpacingBinding);
    const selectedPrefab = useValue(selectedPrefabBinding);
    const prefabOptionsJson = useValue(prefabOptionsBinding);
    const selectedBusVehicles = useValue(selectedBusVehiclesBinding);
    const busVehicleOptionsJson = useValue(busVehicleOptionsBinding);
    const defaultTicketPrice = useValue(defaultTicketPriceBinding);
    const ticketPriceMax = useValue(ticketPriceMaxBinding);
    const customizationStatus = useValue(customizationStatusBinding);
    const modVersion = useValue(modVersionBinding);
    const networkStatsJson = useValue(networkStatsJsonBinding);
    const diagnosticsJson = useValue(diagnosticsJsonBinding);
    const highlightDiag = useValue(highlightDiagBinding);
    const preserveBikeLanes = useValue(preserveBikeLanesBinding);

    // District & Stops-only values
    const districtsListJson = useValue(districtsListBinding);
    const selectedDistrict = useValue(selectedDistrictBinding);
    const stopsOnlyStatus = useValue(stopsOnlyStatusBinding);

    const [activeTab, setActiveTab] = useState<TabMode>("lines");
    const [expandedRoutes, setExpandedRoutes] = useState<Record<number, boolean>>({});
    const [diagExpanded, setDiagExpanded] = useState(true);
    const [position, setPosition] = useState(() => ({
        x: Math.max(40, window.innerWidth - 600),
        y: 88
    }));
    const [confirmDialog, setConfirmDialog] = useState<{
        title: string;
        message: string;
        action: () => void;
    } | null>(null);

    const districtsList: DistrictOption[] = useMemo(() => {
        try {
            const parsed = JSON.parse(districtsListJson);
            return Array.isArray(parsed) && parsed.length > 0 ? parsed : [{ id: 0, name: t("District.AllCity", "All City") }];
        } catch {
            return [{ id: 0, name: t("District.AllCity", "All City") }];
        }
    }, [districtsListJson, t]);

    const selectedDistrictName = useMemo(() => {
        const found = districtsList.find(d => d.id === selectedDistrict);
        return found ? found.name : t("District.AllCity", "All City");
    }, [districtsList, selectedDistrict, t]);

    const routes: PlannedRoute[] = useMemo(() => {
        if (!planJson || planJson === "[]") return [];
        try {
            const parsed = JSON.parse(planJson);
            return Array.isArray(parsed) ? parsed : [];
        } catch {
            return [];
        }
    }, [planJson]);

    const networkStats: NetworkStatsSummary = useMemo(() => {
        try {
            const parsed = JSON.parse(networkStatsJson || "{}");
            return {
                ExistingLineCount: Number(parsed?.ExistingLineCount ?? 0),
                ExistingStopCount: Number(parsed?.ExistingStopCount ?? 0),
                BusDepotCount: Number(parsed?.BusDepotCount ?? 0),
                BrokenLineCount: Number(parsed?.BrokenLineCount ?? 0),
                Issues: Number(parsed?.Issues ?? 0),
            };
        } catch {
            return { ExistingLineCount: 0, ExistingStopCount: 0, BusDepotCount: 0, BrokenLineCount: 0, Issues: 0 };
        }
    }, [networkStatsJson]);

    const diagnostics = useMemo<NetworkHealthSummary | null>(() => {
        try {
            const parsed = JSON.parse(diagnosticsJson || "{}");
            return parsed && typeof parsed.RoadEdgeCount === "number" ? parsed : null;
        } catch {
            return null;
        }
    }, [diagnosticsJson]);

    useEffect(() => {
        const kick = () => window.dispatchEvent(new Event("resize"));
        const raf = requestAnimationFrame(kick);
        const timer = setTimeout(kick, 60);
        return () => {
            cancelAnimationFrame(raf);
            clearTimeout(timer);
        };
    }, [activeTab, planJson, prefabOptionsJson, busVehicleOptionsJson, diagnosticsJson, diagExpanded]);

    // Network stats
    const { enabledRouteCount, enabledStopCount, totalDistanceKm } = useMemo(() => {
        let routeCount = 0;
        let stopCount = 0;
        let dist = 0;

        for (const route of routes) {
            if (route && route.enabled) {
                routeCount++;
                dist += route.lengthKm || 0;
                if (Array.isArray(route.stops)) {
                    stopCount += route.stops.filter(s => s && s.enabled).length;
                }
            }
        }

        return {
            enabledRouteCount: routeCount,
            enabledStopCount: stopCount,
            totalDistanceKm: Math.round(dist * 10) / 10
        };
    }, [routes]);

    const prefabOptions: StopModelOption[] = useMemo(() => {
        try {
            const parsed = JSON.parse(prefabOptionsJson);
            if (Array.isArray(parsed) && parsed.length > 0) {
                const filtered = parsed
                    .map((item: any) => {
                        if (typeof item === "string") {
                            return {
                                name: item,
                                icon: "Media/Game/Icons/BusStop.svg"
                            };
                        }
                        return {
                            name: item.name || "",
                            icon: item.icon || "Media/Game/Icons/BusStop.svg"
                        };
                    })
                    .filter(opt => {
                        if (!opt.name || opt.name.toLowerCase() === "all") return false;
                        const lower = opt.name.toLowerCase();
                        return !lower.includes("integrated") && !lower.includes("placeholder") && !lower.includes("platform");
                    });
                if (filtered.length > 0) {
                    return filtered;
                }
            }
        } catch {
            // Ignore error and use default fallback below
        }

        return Object.keys(BUS_STOP_MODELS)
            .filter(key => key.toLowerCase() !== "all")
            .map(key => ({
                name: key,
                icon: "Media/Game/Icons/BusStop.svg"
            }));
    }, [prefabOptionsJson]);

    const selectedPrefabSet: Set<string> = useMemo(() => {
        if (!selectedPrefab || selectedPrefab === "All") {
            return new Set(prefabOptions.map(o => o.name));
        }
        const tokens = selectedPrefab.split(/[,;]/).map(s => s.trim()).filter(Boolean);
        if (tokens.length === 0) {
            return new Set(prefabOptions.map(o => o.name));
        }
        const validNames = new Set(prefabOptions.map(o => o.name));
        const matched = tokens.filter(t => validNames.has(t));
        if (matched.length === 0) {
            return new Set(prefabOptions.map(o => o.name));
        }
        return new Set(matched);
    }, [selectedPrefab, prefabOptions]);

    const togglePrefab = (prefabName: string) => {
        const next = new Set(selectedPrefabSet);
        if (next.has(prefabName)) {
            if (next.size <= 1) return;
            next.delete(prefabName);
        } else {
            next.add(prefabName);
        }
        const csv = Array.from(next).join(",");
        trigger("autoBusLines", "setStopPrefab", csv);
    };

    const selectAllPrefabs = () => {
        trigger("autoBusLines", "setStopPrefab", "All");
    };

    const selectBusStopKind = (wantShelter: boolean) => {
        const matching = prefabOptions
            .filter(o => {
                const info = getBusStopModelInfo(o.name, o.icon);
                const text = `${info.title} ${info.subtitle} ${o.name}`.toLowerCase();
                const isShelter = text.includes("shelter") || text.includes("canopy");
                return wantShelter ? isShelter : !isShelter;
            })
            .map(o => o.name);
        if (matching.length > 0) {
            trigger("autoBusLines", "setStopPrefab", matching.join(","));
        }
    };

    const busVehicleOptions: BusVehicleOption[] = useMemo(() => {
        try {
            const parsed = JSON.parse(busVehicleOptionsJson);
            if (!Array.isArray(parsed)) return [];
            return parsed
                .filter((item: any) => item && typeof item.name === "string")
                .map((item: any) => ({
                    name: item.name,
                    title: typeof item.title === "string" && item.title ? item.title : item.name,
                    icon: typeof item.icon === "string" && item.icon ? item.icon : "Media/Game/Icons/Bus.svg",
                    capacity: typeof item.capacity === "number" ? item.capacity : 0,
                    isElectric: !!item.isElectric,
                    isSupported: item.isSupported !== false,
                }));
        } catch {
            return [];
        }
    }, [busVehicleOptionsJson]);

    const selectedBusVehicleSet: Set<string> = useMemo(() => {
        if (!selectedBusVehicles || selectedBusVehicles === "Default") {
            return new Set();
        }
        const supportedNames = new Set(busVehicleOptions.filter(v => v.isSupported).map(v => v.name));
        const tokens = selectedBusVehicles
            .split(/[,;]/)
            .map(s => s.trim())
            .filter(name => name && (busVehicleOptions.length === 0 || supportedNames.has(name)));
        return new Set(tokens);
    }, [selectedBusVehicles, busVehicleOptions]);

    const toggleBusVehicle = (veh: BusVehicleOption) => {
        if (!veh.isSupported) return;
        const next = new Set(selectedBusVehicleSet);
        if (next.has(veh.name)) {
            next.delete(veh.name);
        } else {
            next.add(veh.name);
        }
        trigger("autoBusLines", "setBusVehicles", next.size === 0 ? "Default" : Array.from(next).join(","));
    };

    const busSelectionSummary = useMemo(() => {
        if (selectedBusVehicleSet.size === 0) {
            return t("Fleet.BusType.Auto", "Auto (Depot Default)");
        }
        if (selectedBusVehicleSet.size === 1) {
            const onlyName = Array.from(selectedBusVehicleSet)[0];
            const found = busVehicleOptions.find(v => v.name === onlyName);
            return found ? found.title : onlyName;
        }
        return t("Fleet.BusType.CountSelected", "{0} Models Selected", selectedBusVehicleSet.size);
    }, [selectedBusVehicleSet, busVehicleOptions, t]);

    const ticketPriceSummary = useMemo(() => {
        const price = Math.max(0, defaultTicketPrice);
        if (price === 0) {
            return t("Fleet.Price.Free", "Free ($0)");
        }
        return `$${price}`;
    }, [defaultTicketPrice, t]);

    const ticketPricePresets = useMemo(() => {
        const candidates = [0, 5, 8, 10, 15, 20];
        return candidates.filter(p => p >= 0 && p <= ticketPriceMax);
    }, [ticketPriceMax]);

    const densityModes = ["Balanced", "Dense", "Ultra", "Low", "Custom"];

    const panelDragCleanupRef = useRef<(() => void) | null>(null);
    useEffect(() => () => {
        panelDragCleanupRef.current?.();
    }, []);

    // Dragging logic
    const handleHeaderMouseDown = (e: React.MouseEvent) => {
        if (e.button !== 0) return;
        const target = e.target as HTMLElement;
        if (target.closest('button')) return;

        e.preventDefault();
        panelDragCleanupRef.current?.();
        const startX = e.clientX;
        const startY = e.clientY;
        const initialX = position.x;
        const initialY = position.y;

        const handleMouseMove = (ev: MouseEvent) => {
            const dx = ev.clientX - startX;
            const dy = ev.clientY - startY;
            setPosition({
                x: Math.max(10, Math.min(window.innerWidth - 600, initialX + dx)),
                y: Math.max(10, Math.min(window.innerHeight - 200, initialY + dy))
            });
        };

        const cleanup = () => {
            window.removeEventListener("mousemove", handleMouseMove);
            window.removeEventListener("mouseup", handleMouseUp);
            panelDragCleanupRef.current = null;
        };

        const handleMouseUp = () => {
            cleanup();
        };

        panelDragCleanupRef.current = cleanup;
        window.addEventListener("mousemove", handleMouseMove);
        window.addEventListener("mouseup", handleMouseUp);
    };

    const toggleExpand = (routeId: number) => {
        setExpandedRoutes(prev => ({
            ...prev,
            [routeId]: !prev[routeId]
        }));
    };

    const handleToggleRoute = (routeId: number, currentEnabled: boolean) => {
        trigger("autoBusLines", "toggleRoute", routeId, !currentEnabled);
    };

    const handleToggleStop = (routeId: number, stopIndex: number, currentEnabled: boolean) => {
        trigger("autoBusLines", "toggleStop", routeId, stopIndex, !currentEnabled);
    };

    const handleFocusStop = (stop: PlannedStop) => {
        trigger("autoBusLines", "focusStop", stop.posX, stop.posY, stop.posZ);
    };

    const handleNewPlan = () => {
        trigger("autoBusLines", "newPlan");
    };

    const handleDiscard = () => {
        trigger("autoBusLines", "discardPlan");
    };

    const handleBuildSelected = () => {
        trigger("autoBusLines", "buildSelected");
    };

    const handleGenerateInitial = () => {
        trigger("autoBusLines", "generatePlan");
    };

    const confirmAndExecute = (title: string, message: string, onConfirm: () => void) => {
        setConfirmDialog({
            title,
            message,
            action: onConfirm,
        });
    };

    const headerContent = (
        <div className={styles.header} onMouseDown={handleHeaderMouseDown}>
            <div className={styles.headerTitleGroup}>
                <Icon src="Media/Game/Icons/Bus.svg" className={styles.headerIcon} />
                <span className={styles.headerText}>{t("Header.Title", "Auto Bus Lines")}</span>
                <span className={styles.versionTag}>v{modVersion}</span>
                {routes.length > 0 && activeTab === "lines" && (
                    <span className={styles.badge}>{t("Header.Variant", "Variant #{0}", planSeed + 1)}</span>
                )}
            </div>
            <button
                type="button"
                className={styles.closeBtn}
                onClick={onClose}
            >
                ×
            </button>
        </div>
    );

    const renderDistrictSelector = (subtext: string) => (
        <div className={styles.districtRow}>
            <div className={styles.districtLabelGroup}>
                <span className={styles.districtLabel}>{t("District.Label", "District Area Scope")}</span>
                <span className={styles.districtSubtext}>{subtext}</span>
            </div>
            <DistrictDropdown
                selectedId={selectedDistrict}
                districts={districtsList}
                onSelect={(id) => trigger("autoBusLines", "setSelectedDistrict", id)}
            />
        </div>
    );

    const renderBusVehicleGrid = () => (
        <div className={styles.prefabGrid}>
            <div
                key="Default"
                className={`${styles.prefabCard} ${selectedBusVehicleSet.size === 0 ? styles.prefabActive : ""}`}
                onClick={() => trigger("autoBusLines", "setBusVehicles", "Default")}
            >
                <div className={styles.prefabThumbnail}>
                    <div className={styles.prefabLogoWrapper}>
                        <Icon src="Media/Game/Icons/Bus.svg" className={styles.prefabLogoIcon} />
                    </div>
                    <div className={`${styles.prefabCheckBadge} ${selectedBusVehicleSet.size === 0 ? styles.prefabCheckBadgeChecked : ""}`}>
                        {selectedBusVehicleSet.size === 0 && <Icon src="Media/Glyphs/Checkmark.svg" className={styles.prefabCheckIcon} tinted={true} />}
                    </div>
                </div>
                <div className={styles.prefabInfo}>
                    <span className={styles.prefabName}>{t("Fleet.BusType.Auto", "Auto (Depot Default)")}</span>
                    <span className={styles.prefabSubtitle}>{t("Fleet.BusType.AutoDesc", "City Depots Decide")}</span>
                </div>
                <span className={`${styles.prefabTag} ${selectedBusVehicleSet.size === 0 ? styles.prefabTagActive : ""}`}>
                    {selectedBusVehicleSet.size === 0 ? t("Prefab.Active", "Active") : "Default"}
                </span>
            </div>
            {busVehicleOptions.map((veh) => {
                const isSelected = veh.isSupported && selectedBusVehicleSet.has(veh.name);
                const useImgTag = veh.icon.startsWith("thumbnail://") || veh.icon.startsWith("data:") || veh.icon.endsWith(".png");
                const energyLabel = veh.isElectric
                    ? t("Fleet.BusType.Electric", "Electric")
                    : t("Fleet.BusType.Fuel", "Fuel");
                return (
                    <div
                        key={veh.name}
                        className={`${styles.prefabCard} ${isSelected ? styles.prefabActive : ""} ${!veh.isSupported ? styles.prefabDisabled : ""}`}
                        onClick={() => toggleBusVehicle(veh)}
                    >
                        <div className={styles.prefabThumbnail}>
                            {useImgTag ? (
                                <img src={veh.icon} className={styles.prefabModelImg} alt={veh.title} />
                            ) : (
                                <div className={styles.prefabLogoWrapper}>
                                    <Icon src={veh.icon} className={styles.prefabLogoIcon} />
                                </div>
                            )}
                            {veh.isSupported && (
                                <div className={`${styles.prefabCheckBadge} ${isSelected ? styles.prefabCheckBadgeChecked : ""}`}>
                                    {isSelected && <Icon src="Media/Glyphs/Checkmark.svg" className={styles.prefabCheckIcon} tinted={true} />}
                                </div>
                            )}
                        </div>
                        <div className={styles.prefabInfo}>
                            <span className={styles.prefabName}>{veh.title}</span>
                            <span className={styles.prefabSubtitle}>
                                {t("Fleet.BusType.CapacityEnergy", "{0} pax · {1}", veh.capacity, energyLabel)}
                            </span>
                        </div>
                        <span className={`${styles.prefabTag} ${!veh.isSupported ? styles.prefabTagWarning : isSelected ? styles.prefabTagActive : ""}`}>
                            {!veh.isSupported
                                ? t("Fleet.BusType.NeedsDepotUpgrade", "Needs Electric Depot")
                                : isSelected
                                ? t("Prefab.Active", "Active")
                                : veh.name}
                        </span>
                    </div>
                );
            })}
        </div>
    );

    const renderFleetSummaryBanner = () => (
        <div className={styles.settingsHintBanner}>
            <div className={styles.settingsHintLeft}>
                <div className={styles.settingsHintBadge}>
                    <Icon src="Media/Game/Icons/Bus.svg" className={styles.settingsHintIcon} />
                </div>
                <div className={styles.settingsHintTexts}>
                    <span className={styles.settingsHintTitle}>{t("Fleet.SummaryTitle", "Bus Type & Ticket Price")}</span>
                    <span className={styles.settingsHintDesc}>
                        {t("Fleet.SummaryDesc", "Bus: {0} · Ticket: {1}", busSelectionSummary, ticketPriceSummary)}
                    </span>
                </div>
            </div>
            <button
                type="button"
                className={styles.settingsHintBtn}
                onClick={() => setActiveTab("settings")}
            >
                <Icon src="Media/Glyphs/Gear.svg" className={styles.settingsHintBtnIcon} tinted={true} />
                <span>{t("Fleet.ConfigureBtn", "Configure")}</span>
            </button>
        </div>
    );

    const renderPrefabGrid = () => (
        <div className={styles.prefabGrid}>
            {prefabOptions.map((opt) => {
                const isSelected = selectedPrefabSet.has(opt.name);
                const model = getBusStopModelInfo(opt.name, opt.icon);
                const modelTitle = model.isCustom ? model.title : t(`StopModel.${model.id}.Title`, model.title);
                const modelSubtitle = model.isCustom
                    ? t("Prefab.CustomSubtitle", model.subtitle)
                    : t(`StopModel.${model.id}.Subtitle`, model.subtitle);
                return (
                    <div
                        key={opt.name}
                        className={`${styles.prefabCard} ${isSelected ? styles.prefabActive : ""}`}
                        onClick={() => togglePrefab(opt.name)}
                    >
                        <div className={styles.prefabThumbnail}>
                            {model.image.startsWith("data:") ? (
                                <img src={model.image} className={styles.prefabModelImg} alt={modelTitle} />
                            ) : (
                                <div className={styles.prefabLogoWrapper}>
                                    <Icon src={model.image} className={styles.prefabLogoIcon} />
                                </div>
                            )}
                            <div className={`${styles.prefabCheckBadge} ${isSelected ? styles.prefabCheckBadgeChecked : ""}`}>
                                {isSelected && <Icon src="Media/Glyphs/Checkmark.svg" className={styles.prefabCheckIcon} tinted={true} />}
                            </div>
                        </div>
                        <div className={styles.prefabInfo}>
                            <span className={styles.prefabName}>{modelTitle}</span>
                            <span className={styles.prefabSubtitle}>{modelSubtitle}</span>
                        </div>
                        <span className={`${styles.prefabTag} ${isSelected ? styles.prefabTagActive : (model.isCustom ? styles.prefabTagCustom : "")}`}>
                            {isSelected ? t("Prefab.Active", "Active") : opt.name}
                        </span>
                    </div>
                );
            })}
        </div>
    );

    const renderStopsGenerator = () => (
        <Scrollable vertical trackVisibility="always" key="stops-scroll" className={styles.settingsScrollable}>
            <div className={styles.settingsList}>
                <div className={styles.infoBanner}>
                    <Icon src="Media/Game/Icons/BusStop.svg" className={styles.headerIcon} />
                    <span>
                        {t("Stops.Banner", "Generate roadside bus stops along streets without drawing transit routes or requiring bus depots. Place stops across your district and assign lines manually whenever you are ready.")}
                    </span>
                </div>

                {/* District Filter */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Stops.TargetDistrict", "Target District / Area")}</div>
                    {renderDistrictSelector(t("District.Hint.Stops", "Scope stop placement and cleanup to a specific district or citywide"))}
                </div>

                {/* Spacing & Density Configuration */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Stops.DensityGroup", "Stop Density & Spacing")}</div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Stops.Density", "Stop Density")}</span>
                            <span className={styles.settingDesc}>
                                {t("Stops.Density.Desc", "Corridor placement frequency.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <div className={styles.pillGroup}>
                                {densityModes.map((mode) => (
                                    <button
                                        key={mode}
                                        type="button"
                                        className={`${styles.pillBtn} ${(stopDensity || "Balanced").toLowerCase() === mode.toLowerCase() ? styles.pillActive : ""}`}
                                        onClick={() => trigger("autoBusLines", "setStopDensity", mode)}
                                    >
                                        {t(`Density.${mode}`, mode)}
                                    </button>
                                ))}
                            </div>
                        </div>
                    </div>

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>
                                {t("Spacing.Title", "Target Stop Spacing")}
                                <span className={styles.prefabCounterBadge}>{targetSpacing || 200} m</span>
                            </span>
                            <span className={styles.settingDesc}>
                                {t("Stops.Spacing.Desc", "Spacing interval between bus stops along road corridors.")}
                            </span>
                        </div>
                        <SliderInput
                            value={targetSpacing || 200}
                            min={60}
                            max={1000}
                            step={10}
                            unit="m"
                            multiplier={1}
                            onChange={(val) => trigger("autoBusLines", "setTargetSpacing", val)}
                        />
                        <div className={styles.presetGroup}>
                            {[75, 120, 200, 350, 600, 1000].map((dist) => (
                                <button
                                    key={dist}
                                    type="button"
                                    className={`${styles.presetBtn} ${targetSpacing === dist ? styles.presetActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setTargetSpacing", dist)}
                                >
                                    {dist}m
                                </button>
                            ))}
                        </div>
                    </div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("DeadEnd.Title", "Prevent Dead End Stops")}</span>
                            <span className={styles.settingDesc}>
                                {t("Stops.DeadEnd.Desc", "Skip cul-de-sacs and dead-end streets to prevent problematic bus turns.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <ToggleSwitch
                                checked={excludeDeadEnds}
                                onChange={(checked) => trigger("autoBusLines", "setExcludeDeadEnds", checked)}
                            />
                        </div>
                    </div>

                    {excludeDeadEnds && (
                        <div className={styles.settingsRowStacked}>
                            <div className={styles.settingInfo}>
                                <span className={styles.settingTitle}>
                                    {t("DeadEnd.Threshold", "Long Dead-End Threshold")}
                                    <span className={styles.prefabCounterBadge}>{deadEndThreshold || 300} m</span>
                                </span>
                                <span className={styles.settingDesc}>
                                    {t("DeadEnd.Threshold.Desc", "Allow bus stops on dead-end roads if their length exceeds this distance.")}
                                </span>
                            </div>
                            <SliderInput
                                value={deadEndThreshold || 300}
                                min={50}
                                max={2000}
                                step={25}
                                unit="m"
                                multiplier={1}
                                onChange={(val) => trigger("autoBusLines", "setDeadEndThreshold", val)}
                            />
                            <div className={styles.presetGroup}>
                                {[100, 200, 350, 500, 800].map((dist) => (
                                    <button
                                        key={dist}
                                        type="button"
                                        className={`${styles.presetBtn} ${deadEndThreshold === dist ? styles.presetActive : ""}`}
                                        onClick={() => trigger("autoBusLines", "setDeadEndThreshold", dist)}
                                    >
                                        {dist}m
                                    </button>
                                ))}
                            </div>
                        </div>
                    )}
                </div>

                {/* Bus Stop Model Picker */}
                <div className={styles.settingsGroup}>
                    <div className={styles.prefabSectionHeader}>
                        <div className={styles.settingInfo}>
                            <div style={{ display: "flex", flexDirection: "row", alignItems: "center", flexWrap: "wrap" }}>
                                <span className={styles.settingsGroupTitle}>{t("Prefab.Models", "Bus Stop Models")}</span>
                                <span className={styles.prefabCounterBadge}>
                                    {selectedPrefabSet.size === prefabOptions.length
                                        ? t("Prefab.AllSelectedMix", "All Selected (Random Mix)")
                                        : t("Prefab.CountActiveMix", "{0} of {1} Active (Random Mix)", selectedPrefabSet.size, prefabOptions.length)}
                                </span>
                            </div>
                            <span className={styles.settingDesc}>
                                {t("Prefab.Desc", "Select which bus stop models to spawn. Multiple selections will be randomly mixed along routes.")}
                            </span>
                        </div>
                        <div className={styles.prefabQuickActions}>
                            <button
                                type="button"
                                className={styles.prefabQuickBtn}
                                onClick={() => selectBusStopKind(true)}
                            >
                                {t("Prefab.SheltersOnly", "Shelters")}
                            </button>
                            <button
                                type="button"
                                className={styles.prefabQuickBtn}
                                onClick={() => selectBusStopKind(false)}
                            >
                                {t("Prefab.SignsOnly", "Signs")}
                            </button>
                            <button
                                type="button"
                                className={styles.prefabQuickBtn}
                                onClick={selectAllPrefabs}
                                disabled={selectedPrefabSet.size === prefabOptions.length}
                            >
                                {t("Prefab.SelectAll", "Select All")}
                            </button>
                        </div>
                    </div>
                    {renderPrefabGrid()}
                </div>

                {/* Stop Placement Actions */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Stops.Actions", "Stops Generator Actions")}</div>

                    <div className={styles.actionGrid}>
                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeScan}`}>
                                    <Icon src="Media/Game/Icons/BusStop.svg" className={styles.actionBadgeIcon} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Stops.Place.Title", "Place Stops in Area")}</span>
                                    <span className={styles.actionCardDesc}>
                                        {t("Stops.Place.Desc", "Place curbside bus stops along roads in {0} without creating transit routes.", selectedDistrictName)}
                                    </span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.scanBtn}`}
                                onClick={() => trigger("autoBusLines", "placeStopsOnly")}
                            >
                                <Icon src="Media/Game/Icons/BusStop.svg" className={styles.maintBtnIcon} />
                                <span>{t("Stops.Place.Button", "Place Stops")}</span>
                            </button>
                        </div>

                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeDelete}`}>
                                    <Icon src="Media/Glyphs/Trash.svg" className={styles.actionBadgeIcon} tinted={true} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Stops.Clear.Title", "Clear Unused Stops")}</span>
                                    <span className={styles.actionCardDesc}>
                                        {t("Stops.Clear.Desc", "Remove orphaned roadside bus stops in {0} that have no active transit lines.", selectedDistrictName)}
                                    </span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.deleteBtn}`}
                                onClick={() => confirmAndExecute(
                                    t("Stops.Clear.ConfirmTitle", "Clear Unused Bus Stops"),
                                    t("Stops.Clear.ConfirmMsg", "Remove all roadside bus stops in \"{0}\" that are not currently assigned to any transit line? Stations and depots will be preserved.", selectedDistrictName),
                                    () => trigger("autoBusLines", "clearUnusedStops")
                                )}
                            >
                                <Icon src="Media/Glyphs/Trash.svg" className={styles.maintBtnIcon} tinted={true} />
                                <span>{t("Stops.Clear.Button", "Clear Unused")}</span>
                            </button>
                        </div>
                    </div>
                </div>

                {stopsOnlyStatus && (
                    <div className={styles.successBanner}>
                        <Icon src="Media/Glyphs/Checkmark.svg" className={styles.maintBtnIcon} tinted={true} />
                        <span>{stopsOnlyStatus}</span>
                    </div>
                )}
            </div>
        </Scrollable>
    );

    const renderSettings = () => (
        <Scrollable vertical trackVisibility="always" key="settings-scroll" className={styles.settingsScrollable}>
            <div className={styles.settingsList}>
                {/* Bus Type & Ticket Price */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Fleet.GroupTitle", "Bus Type & Ticket Price")}</div>

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.prefabSectionHeader}>
                            <div className={styles.settingInfo}>
                                <span className={styles.settingTitle}>
                                    {t("Fleet.BusType.Title", "Bus Vehicle Type")}
                                    <span className={styles.prefabCounterBadge}>{busSelectionSummary}</span>
                                </span>
                                <span className={styles.settingDesc}>
                                    {t("Fleet.BusType.Desc", "Select bus models for new lines, or apply to existing lines.")}
                                </span>
                            </div>
                            <div className={styles.prefabQuickActions}>
                                <button
                                    type="button"
                                    className={styles.prefabQuickBtn}
                                    onClick={() => trigger("autoBusLines", "setBusVehicles", "Default")}
                                    disabled={selectedBusVehicleSet.size === 0}
                                >
                                    {t("Fleet.BusType.ResetAuto", "Auto")}
                                </button>
                            </div>
                        </div>
                        {renderBusVehicleGrid()}
                    </div>

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>
                                {t("Fleet.Price.Title", "Ticket Price")}
                                <span className={styles.prefabCounterBadge}>{ticketPriceSummary}</span>
                            </span>
                            <span className={styles.settingDesc}>
                                {t("Fleet.Price.Desc", "Default fare for new lines, or apply to existing lines.")}
                            </span>
                        </div>
                        <SliderInput
                            value={Math.max(0, defaultTicketPrice)}
                            min={0}
                            max={Math.max(1, ticketPriceMax)}
                            step={1}
                            unit="$"
                            multiplier={1}
                            onChange={(val) => trigger("autoBusLines", "setDefaultTicketPrice", val)}
                        />
                        <div className={styles.presetGroup}>
                            {ticketPricePresets.map((price) => (
                                <button
                                    key={price}
                                    type="button"
                                    className={`${styles.presetBtn} ${defaultTicketPrice === price ? styles.presetActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setDefaultTicketPrice", price)}
                                >
                                    {price === 0 ? t("Fleet.Price.Free", "Free ($0)") : `$${price}`}
                                </button>
                            ))}
                        </div>
                    </div>

                    <div style={{ marginTop: "4rem" }}>
                        {renderDistrictSelector(t("Fleet.DistrictHint", "Target district for bulk updates"))}
                    </div>

                    <div className={styles.actionGrid}>
                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeScan}`}>
                                    <Icon src="Media/Game/Icons/Bus.svg" className={styles.actionBadgeIcon} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Fleet.ApplyBus.Title", "Apply Bus Type to Existing Lines")}</span>
                                    <span className={styles.actionCardDesc}>
                                        {t("Fleet.ApplyBus.Desc", "Update active bus lines in {0} to {1}.", selectedDistrictName, busSelectionSummary)}
                                    </span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.scanBtn}`}
                                onClick={() => confirmAndExecute(
                                    t("Fleet.ApplyBus.ConfirmTitle", "Apply Bus Type to Existing Lines"),
                                    t("Fleet.ApplyBus.ConfirmMsg", "Switch active bus lines in \"{0}\" to \"{1}\"?", selectedDistrictName, busSelectionSummary),
                                    () => trigger("autoBusLines", "applyBusTypeToExisting")
                                )}
                            >
                                <Icon src="Media/Game/Icons/Bus.svg" className={styles.maintBtnIcon} />
                                <span>{t("Fleet.Apply.Button", "Apply")}</span>
                            </button>
                        </div>

                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeRepair}`}>
                                    <Icon src="Media/Glyphs/Checkmark.svg" className={styles.actionBadgeIcon} tinted={true} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Fleet.ApplyPrice.Title", "Apply Ticket Price to Existing Lines")}</span>
                                    <span className={styles.actionCardDesc}>
                                        {t("Fleet.ApplyPrice.Desc", "Set fare to {0} on active bus lines in {1}.", ticketPriceSummary, selectedDistrictName)}
                                    </span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.repairBtn}`}
                                onClick={() => trigger("autoBusLines", "applyTicketPriceToExisting")}
                            >
                                <Icon src="Media/Glyphs/Checkmark.svg" className={styles.maintBtnIcon} tinted={true} />
                                <span>{t("Fleet.Apply.Button", "Apply")}</span>
                            </button>
                        </div>
                    </div>

                    {customizationStatus && (
                        <div className={styles.successBanner}>
                            <Icon src="Media/Glyphs/Checkmark.svg" className={styles.maintBtnIcon} tinted={true} />
                            <span>{customizationStatus}</span>
                        </div>
                    )}
                </div>

                {/* Line Appearance & Color */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Settings.Appearance", "Line Appearance & Color")}</div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.ColorScheme", "Line Color Scheme")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.ColorScheme.Desc", "Per Station groups routes by hub/terminal. Random assigns distinct rainbow colors.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <div className={styles.pillGroup}>
                                <button
                                    type="button"
                                    className={`${styles.pillBtn} ${lineColorMode === "perStation" ? styles.pillActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setColorMode", "perStation")}
                                >
                                    {t("Settings.Color.PerStation", "Per Station")}
                                </button>
                                <button
                                    type="button"
                                    className={`${styles.pillBtn} ${lineColorMode === "random" ? styles.pillActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setColorMode", "random")}
                                >
                                    {t("Settings.Color.Random", "Random Rainbow")}
                                </button>
                            </div>
                        </div>
                    </div>
                </div>

                {/* Route & Line Sizing */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Settings.Sizing", "Route & Line Sizing")}</div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.ConnectHubs", "Connect Transit Hubs")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.ConnectHubs.Desc", "Add express shuttle lines linking bus, train, metro, and other passenger stations.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <ToggleSwitch
                                checked={connectTransitHubs}
                                onChange={(checked) => trigger("autoBusLines", "setConnectTransitHubs", checked)}
                            />
                        </div>
                    </div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.MinStops", "Minimum Stops Per Line")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.MinStops.Desc", "Minimum stops required to form a valid bus transit loop (3–30).")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <div className={styles.stepperControl}>
                                <button
                                    type="button"
                                    className={styles.stepperBtn}
                                    onClick={() => trigger("autoBusLines", "setMinStops", Math.max(3, minStops - 1))}
                                >
                                    −
                                </button>
                                <div className={styles.stepperValue}>{minStops}</div>
                                <button
                                    type="button"
                                    className={styles.stepperBtn}
                                    onClick={() => trigger("autoBusLines", "setMinStops", Math.min(30, minStops + 1))}
                                >
                                    +
                                </button>
                            </div>
                        </div>
                    </div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.MaxStops", "Maximum Stops Per Line")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.MaxStops.Desc", "Maximum stops on a single bus route before closing loop (4–50).")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <div className={styles.stepperControl}>
                                <button
                                    type="button"
                                    className={styles.stepperBtn}
                                    onClick={() => trigger("autoBusLines", "setMaxStops", Math.max(4, maxStops - 1))}
                                >
                                    −
                                </button>
                                <div className={styles.stepperValue}>{maxStops}</div>
                                <button
                                    type="button"
                                    className={styles.stepperBtn}
                                    onClick={() => trigger("autoBusLines", "setMaxStops", Math.min(50, maxStops + 1))}
                                >
                                    +
                                </button>
                            </div>
                        </div>
                    </div>

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>
                                {t("Settings.MaxLength", "Maximum Route Length")}
                                <span className={styles.prefabCounterBadge}>{((maxRouteLength || 15000) / 1000).toFixed(1)} km</span>
                            </span>
                            <span className={styles.settingDesc}>
                                {t("Settings.MaxLength.Desc", "Maximum loop distance. Loops exceeding this length are split into smaller routes.")}
                            </span>
                        </div>
                        <SliderInput
                            value={maxRouteLength || 15000}
                            min={2000}
                            max={50000}
                            step={500}
                            unit="km"
                            multiplier={0.001}
                            onChange={(val) => trigger("autoBusLines", "setMaxRouteLength", val)}
                        />
                        <div className={styles.presetGroup}>
                            {[5000, 10000, 15000, 20000, 30000].map((dist) => (
                                <button
                                    key={dist}
                                    type="button"
                                    className={`${styles.presetBtn} ${maxRouteLength === dist ? styles.presetActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setMaxRouteLength", dist)}
                                >
                                    {dist / 1000} km
                                </button>
                            ))}
                        </div>
                    </div>
                </div>

                {/* Stop Placement Defaults */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Settings.Defaults", "Default Stop Placement & Spacing")}</div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.Density", "Bus Stop Density")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.Density.Desc", "Preset corridor density or custom target distance.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <div className={styles.pillGroup}>
                                {densityModes.map((mode) => (
                                    <button
                                        key={mode}
                                        type="button"
                                        className={`${styles.pillBtn} ${(stopDensity || "Balanced").toLowerCase() === mode.toLowerCase() ? styles.pillActive : ""}`}
                                        onClick={() => trigger("autoBusLines", "setStopDensity", mode)}
                                    >
                                        {t(`Density.${mode}`, mode)}
                                    </button>
                                ))}
                            </div>
                        </div>
                    </div>

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>
                                {t("Spacing.Title", "Target Stop Spacing")}
                                <span className={styles.prefabCounterBadge}>{targetSpacing || 200} m</span>
                            </span>
                            <span className={styles.settingDesc}>
                                {t("Settings.Spacing.Desc", "Distance between bus stops along roads and corridors.")}
                            </span>
                        </div>
                        <SliderInput
                            value={targetSpacing || 200}
                            min={60}
                            max={1000}
                            step={10}
                            unit="m"
                            multiplier={1}
                            onChange={(val) => trigger("autoBusLines", "setTargetSpacing", val)}
                        />
                        <div className={styles.presetGroup}>
                            {[75, 120, 200, 350, 600, 1000].map((dist) => (
                                <button
                                    key={dist}
                                    type="button"
                                    className={`${styles.presetBtn} ${targetSpacing === dist ? styles.presetActive : ""}`}
                                    onClick={() => trigger("autoBusLines", "setTargetSpacing", dist)}
                                >
                                    {dist}m
                                </button>
                            ))}
                        </div>
                    </div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("DeadEnd.Title", "Prevent Dead End Stops")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.DeadEnd.Desc", "Exclude cul-de-sacs and dead-end roads from stop placement to avoid difficult U-turns.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <ToggleSwitch
                                checked={excludeDeadEnds}
                                onChange={(checked) => trigger("autoBusLines", "setExcludeDeadEnds", checked)}
                            />
                        </div>
                    </div>

                    {excludeDeadEnds && (
                        <div className={styles.settingsRowStacked}>
                            <div className={styles.settingInfo}>
                                <span className={styles.settingTitle}>
                                    {t("DeadEnd.Threshold", "Long Dead-End Threshold")}
                                    <span className={styles.prefabCounterBadge}>{deadEndThreshold || 300} m</span>
                                </span>
                                <span className={styles.settingDesc}>
                                    {t("DeadEnd.Threshold.Desc", "Allow bus stops on dead-end roads if their length exceeds this distance.")}
                                </span>
                            </div>
                            <SliderInput
                                value={deadEndThreshold || 300}
                                min={50}
                                max={2000}
                                step={25}
                                unit="m"
                                multiplier={1}
                                onChange={(val) => trigger("autoBusLines", "setDeadEndThreshold", val)}
                            />
                            <div className={styles.presetGroup}>
                                {[100, 200, 350, 500, 800].map((dist) => (
                                    <button
                                        key={dist}
                                        type="button"
                                        className={`${styles.presetBtn} ${deadEndThreshold === dist ? styles.presetActive : ""}`}
                                        onClick={() => trigger("autoBusLines", "setDeadEndThreshold", dist)}
                                    >
                                        {dist}m
                                    </button>
                                ))}
                            </div>
                        </div>
                    )}

                    <div className={styles.settingsRowStacked}>
                        <div className={styles.prefabSectionHeader}>
                            <div className={styles.settingInfo}>
                                <span className={styles.settingTitle}>
                                    {t("Prefab.Models", "Bus Stop Models")}
                                    <span className={styles.prefabCounterBadge}>
                                        {selectedPrefabSet.size === prefabOptions.length
                                            ? t("Prefab.AllSelectedMix", "All Selected (Random Mix)")
                                            : t("Prefab.CountActive", "{0} of {1} Active", selectedPrefabSet.size, prefabOptions.length)}
                                    </span>
                                </span>
                                <span className={styles.settingDesc}>
                                    {t("Prefab.Desc", "Select which bus stop models to spawn. Multiple selections will be randomly mixed along routes.")}
                                </span>
                            </div>
                            <div className={styles.prefabQuickActions}>
                                <button
                                    type="button"
                                    className={styles.prefabQuickBtn}
                                    onClick={() => selectBusStopKind(true)}
                                >
                                    {t("Prefab.SheltersOnly", "Shelters")}
                                </button>
                                <button
                                    type="button"
                                    className={styles.prefabQuickBtn}
                                    onClick={() => selectBusStopKind(false)}
                                >
                                    {t("Prefab.SignsOnly", "Signs")}
                                </button>
                                <button
                                    type="button"
                                    className={styles.prefabQuickBtn}
                                    onClick={selectAllPrefabs}
                                    disabled={selectedPrefabSet.size === prefabOptions.length}
                                >
                                    {t("Prefab.SelectAll", "Select All")}
                                </button>
                            </div>
                        </div>
                        {renderPrefabGrid()}
                    </div>

                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.PreserveBikeLanes.Title", "Preserve Bike Lanes at Bus Stops")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.PreserveBikeLanes.Desc", "Keep dedicated bike lanes continuous along bus stops instead of merging them into car lanes (omits recessed bus bays on bike-lane streets).")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <ToggleSwitch
                                checked={preserveBikeLanes}
                                onChange={(checked) => trigger("autoBusLines", "setPreserveBikeLanesAtBusStops", checked)}
                            />
                        </div>
                    </div>
                </div>

                {/* Diagnostics & Automation */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Settings.Automation", "Diagnostics & Automation")}</div>
                    <div className={styles.settingsRow}>
                        <div className={styles.settingInfo}>
                            <span className={styles.settingTitle}>{t("Settings.HighlightDiag", "Highlight Road Diagnostics in 3D")}</span>
                            <span className={styles.settingDesc}>
                                {t("Settings.HighlightDiag.Desc", "Draw warning rings on disconnected road areas, one-way dead ends, and broken bus lines.")}
                            </span>
                        </div>
                        <div className={styles.settingControl}>
                            <ToggleSwitch
                                checked={highlightDiag}
                                onChange={(checked) => trigger("autoBusLines", "setHighlightDiagnostics", checked)}
                            />
                        </div>
                    </div>
                </div>

                {/* Maintenance & Tools */}
                <div className={styles.settingsGroup}>
                    <div className={styles.settingsGroupTitle}>{t("Settings.Maintenance", "Network Maintenance & Tools")}</div>

                    <div className={styles.actionGrid}>
                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeRepair}`}>
                                    <Icon src="Media/Glyphs/Gear.svg" className={styles.actionBadgeIcon} tinted={true} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Settings.Repair.Title", "Repair Broken Bus Lines")}</span>
                                    <span className={styles.actionCardDesc}>{t("Settings.Repair.Desc", "Fix pathfinding failures and nudge conflicted stops.")}</span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.repairBtn}`}
                                onClick={() => confirmAndExecute(
                                    t("Settings.Repair.Title", "Repair Broken Bus Lines"),
                                    t("Settings.Repair.ConfirmMsg", "This will scan all bus routes, adjust problematic roadside stop positions that failed pathfinding, and re-calculate route paths. Continue?"),
                                    () => trigger("autoBusLines", "repairRoutes")
                                )}
                            >
                                <Icon src="Media/Glyphs/Gear.svg" className={styles.maintBtnIcon} tinted={true} />
                                <span>{t("Settings.Repair.Button", "Repair")}</span>
                            </button>
                        </div>

                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeNeutral}`}>
                                    <Icon src="Media/Glyphs/Gear.svg" className={styles.actionBadgeIcon} tinted={true} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Settings.ResetBtn", "Restore Defaults")}</span>
                                    <span className={styles.actionCardDesc}>{t("Settings.ResetConfirmMsg", "Reset all Auto Bus Lines spacing, sizing, vehicle, and dead-end preferences back to default values?")}</span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.secondaryMaintBtn}`}
                                onClick={() => confirmAndExecute(
                                    t("Settings.ResetConfirmTitle", "Restore Default Settings"),
                                    t("Settings.ResetConfirmMsg", "Reset all Auto Bus Lines spacing, sizing, vehicle, and dead-end preferences back to default values?"),
                                    () => trigger("autoBusLines", "resetSettings")
                                )}
                            >
                                <Icon src="Media/Glyphs/Gear.svg" className={styles.maintBtnIcon} tinted={true} />
                                <span>{t("Settings.ResetBtn", "Restore Defaults")}</span>
                            </button>
                        </div>

                        <div className={styles.actionCard}>
                            <div className={styles.actionCardLeft}>
                                <div className={`${styles.actionBadge} ${styles.actionBadgeDelete}`}>
                                    <Icon src="Media/Glyphs/Trash.svg" className={styles.actionBadgeIcon} tinted={true} />
                                </div>
                                <div className={styles.actionCardTexts}>
                                    <span className={styles.actionCardTitle}>{t("Settings.DeleteAll.Title", "Delete All Lines & Stops")}</span>
                                    <span className={styles.actionCardDesc}>{t("Settings.DeleteAll.Desc", "Wipe all bus lines and roadside stops city-wide, including manual lines. (Stations & depots preserved).")}</span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={`${styles.maintBtn} ${styles.deleteBtn}`}
                                onClick={() => confirmAndExecute(
                                    t("Settings.DeleteAll.Title", "Delete All Lines & Stops"),
                                    t("Settings.DeleteAll.ConfirmMsg", "Warning: This action deletes ALL bus transit lines and roadside bus stops in your city, including lines and stops you created manually. Stations and depots will be preserved. This action cannot be undone."),
                                    () => trigger("autoBusLines", "deleteAll")
                                )}
                            >
                                <Icon src="Media/Glyphs/Trash.svg" className={styles.maintBtnIcon} tinted={true} />
                                <span>{t("Settings.DeleteAll.Button", "Delete All")}</span>
                            </button>
                        </div>
                    </div>
                </div>

                <div style={{ textAlign: "center", padding: "6rem 0 2rem 0", color: "#64748b", fontSize: "10.5rem" }}>
                    {t("Settings.Footer", "Auto Bus Lines v{0} · Cities: Skylines II", modVersion)}
                </div>
            </div>
        </Scrollable>
    );

    const renderNetworkHealthCard = () => {
        if (!diagnostics) return null;
        const issueCount = diagnostics.Issues ?? networkStats.Issues;
        const hasProblems =
            diagnostics.DisconnectedIslandCount > 0 ||
            diagnostics.OneWayTrapCount > 0 ||
            diagnostics.BrokenLineCount > 0 ||
            diagnostics.BusDepotCount === 0 ||
            !diagnostics.CanPlan;

        const depotWord = diagnostics.BusDepotCount === 1
            ? t("Diagnostics.DepotSingular", "depot")
            : t("Diagnostics.DepotPlural", "depots");

        const networkStatusLabel = diagnostics.RoadEdgeCount === 0
            ? t("Diagnostics.NoRoads", "No paved roads")
            : (diagnostics.IslandCount <= 1 && diagnostics.DisconnectedIslandCount === 0)
            ? t("Diagnostics.Connected", "Connected")
            : t("Diagnostics.SeparateNetworks", "{0} separate networks", diagnostics.IslandCount);

        return (
            <div className={styles.healthCard}>
                <div className={styles.healthHeader} onClick={() => setDiagExpanded(!diagExpanded)}>
                    <span className={styles.healthMeta}>
                        {t("Diagnostics.HeaderStatus", "Road Network Health ({0} · {1} {2})", networkStatusLabel, diagnostics.BusDepotCount, depotWord)}
                    </span>
                    <div className={styles.diagPillRow}>
                        {!hasProblems && (
                            <span className={styles.diagPillGood}>OK</span>
                        )}
                        {diagnostics.BusDepotCount === 0 && (
                            <span className={styles.diagPillErr}>{t("Diagnostics.NoDepotBadge", "No Bus Depot")}</span>
                        )}
                        {diagnostics.DisconnectedIslandCount > 0 && (
                            <span className={styles.diagPillErr}>{diagnostics.DisconnectedIslandCount} {t("Diagnostics.IslandBadge", "Disconnected Area")}</span>
                        )}
                        {diagnostics.OneWayTrapCount > 0 && (
                            <span className={styles.diagPillWarn}>{diagnostics.OneWayTrapCount} {t("Diagnostics.OneWayBadge", "One-Way Trap")}</span>
                        )}
                        {diagnostics.BrokenLineCount > 0 && (
                            <span className={styles.diagPillWarn}>{diagnostics.BrokenLineCount} {t("Diagnostics.BrokenLineBadge", "Broken Line")}</span>
                        )}
                    </div>
                </div>

                {diagExpanded && diagnostics.Diagnostics && diagnostics.Diagnostics.length > 0 && (
                    <div className={styles.diagList}>
                        {diagnostics.Diagnostics.map((item, idx) => (
                            <Tooltip key={`${item.Kind}_${idx}`} tooltip={t("Diagnostics.Focus", "Focus camera on issue")}>
                                <div
                                    className={styles.diagItem}
                                    onMouseEnter={() => trigger("autoBusLines", "hoverDiagnostic", idx)}
                                    onMouseLeave={() => trigger("autoBusLines", "hoverDiagnostic", -1)}
                                    onClick={() => trigger("autoBusLines", "focusPoint", item.X, item.Y, item.Z)}
                                >
                                    <div>
                                        <div className={styles.diagItemTitle}>{item.Title}</div>
                                        <div className={styles.diagItemDetail}>{item.Detail}</div>
                                    </div>
                                    <span className={item.Kind === "DisconnectedIsland" ? styles.diagPillErr : styles.diagPillWarn}>
                                        {item.Kind === "DisconnectedIsland"
                                            ? t("Diagnostics.IslandBadge", "Disconnected Area")
                                            : item.Kind === "BrokenLine"
                                            ? t("Diagnostics.BrokenLineBadge", "Broken Line")
                                            : t("Diagnostics.OneWayBadge", "One-Way Trap")}
                                    </span>
                                </div>
                            </Tooltip>
                        ))}
                    </div>
                )}

                {diagExpanded && !hasProblems && issueCount === 0 && (!diagnostics.Diagnostics || diagnostics.Diagnostics.length === 0) && (
                    <div className={styles.diagHint}>
                        {t("Diagnostics.NoIssues", "All municipal paved roads connect to an operational Bus Depot with valid return paths.")}
                    </div>
                )}

                {diagExpanded && diagnostics.PrimaryWarning && (!diagnostics.Diagnostics || diagnostics.Diagnostics.length === 0) && (
                    <div className={styles.diagHint}>
                        {diagnostics.PrimaryWarning}
                    </div>
                )}
            </div>
        );
    };

    const renderEmptyPlanState = () => (
        <div key="empty-scroll" className={styles.emptyState}>
            {/* City Bus Network Summary Strip (matches AutoTramLines 4-box layout) */}
            <div className={styles.statsRow}>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${styles.statInfo}`}>
                        {networkStats.ExistingLineCount}
                    </span>
                    <span className={styles.statLabel}>{t("Stats.ExistingLines", "Active Lines")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={styles.statValue}>{networkStats.ExistingStopCount}</span>
                    <span className={styles.statLabel}>{t("Stats.ExistingStops", "Bus Stops")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${networkStats.BusDepotCount > 0 ? styles.statGood : styles.statWarn}`}>
                        {networkStats.BusDepotCount}
                    </span>
                    <span className={styles.statLabel}>{t("Stats.Depots", "Depots")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${networkStats.Issues === 0 ? styles.statGood : styles.statWarn}`}>
                        {networkStats.Issues}
                    </span>
                    <span className={styles.statLabel}>{t("Stats.Issues", "Issues")}</span>
                </div>
            </div>

            {planStatus !== "planning" && planStatus !== "building" && (
                <>
                    <div className={styles.section}>
                        {renderDistrictSelector(t("District.Hint.Plan", "Choose a specific district to plan lines for, or plan city-wide"))}
                        <div className={styles.actionToolbar}>
                            <button
                                type="button"
                                className={`${styles.calculateBtn} ${styles.actionBtn}`}
                                onClick={handleGenerateInitial}
                            >
                                {t("Plan.Calculate", "Calculate Transit Plan")}
                            </button>
                        </div>
                    </div>

                    {renderFleetSummaryBanner()}
                </>
            )}

            {(planStatus === "planning" || planStatus === "building") ? (
                <div className={styles.progressBanner}>
                    <div className={styles.progressHeader}>
                        <span className={styles.progressStatusText}>
                            {statusMessage || (planStatus === "planning"
                                ? t("Progress.Planning", "Analyzing road network and calculating transit corridors...")
                                : t("Progress.Building", "Building transit network..."))}
                        </span>
                        <span className={styles.progressPercent}>{Math.round(buildProgress * 100)}%</span>
                    </div>
                    <div className={styles.progressBar}>
                        <div
                            className={styles.progressBarFill}
                            style={{ width: `${Math.max(4, Math.min(100, Math.round(buildProgress * 100)))}%` }}
                        />
                    </div>
                </div>
            ) : statusMessage ? (
                <div className={`${styles.statusBanner} ${diagnostics && !diagnostics.CanPlan ? styles.warnBanner : ""}`}>{statusMessage}</div>
            ) : diagnostics && diagnostics.PrimaryWarning ? (
                <div className={`${styles.statusBanner} ${styles.warnBanner}`}>{diagnostics.PrimaryWarning}</div>
            ) : null}

            <Scrollable vertical trackVisibility="always" key="empty-body-scroll" className={styles.scrollable}>
                <div className={styles.settingsList}>
                    {renderNetworkHealthCard()}

                    <div className={styles.section}>
                        <div className={styles.settingsGroupTitle}>
                            {planStatus === "planning"
                                ? t("Plan.Analyzing.Title", "Analyzing City & Planning Routes...")
                                : planStatus === "building"
                                ? t("Plan.Building.Title", "Building Transit Network...")
                                : t("Plan.None.Title", "No Active Transit Plan")}
                        </div>
                        <div className={styles.emptyDesc}>
                            {planStatus === "planning"
                                ? t("Plan.Analyzing.Desc", "Examining road network corridors, curbside bus stop candidates, and depot loop connections.")
                                : planStatus === "building"
                                ? (statusMessage || t("Plan.Building.Desc", "Staging bus stops and bus lines across frames..."))
                                : t("Plan.None.Desc", "Select a district scope and click below to scan roads and preview proposed bus lines before building.")}
                        </div>
                    </div>

                    {planStatus !== "planning" && planStatus !== "building" && (
                        <div className={styles.settingsHintBanner}>
                            <div className={styles.settingsHintLeft}>
                                <div className={styles.settingsHintBadge}>
                                    <Icon src="Media/Game/Icons/BusStop.svg" className={styles.settingsHintIcon} />
                                </div>
                                <div className={styles.settingsHintTexts}>
                                    <span className={styles.settingsHintTitle}>{t("Plan.StopsOnly.Title", "Need Bus Stops Only?")}</span>
                                    <span className={styles.settingsHintDesc}>
                                        {t("Plan.StopsOnly.Desc", "Switch to the Stops tab to generate standalone bus stops without automated routes.")}
                                    </span>
                                </div>
                            </div>
                            <button
                                type="button"
                                className={styles.settingsHintBtn}
                                onClick={() => setActiveTab("stops")}
                            >
                                <Icon src="Media/Game/Icons/BusStop.svg" className={styles.settingsHintBtnIcon} />
                                <span>{t("Plan.StopsOnly.Button", "Stops Tab")}</span>
                            </button>
                        </div>
                    )}
                </div>
            </Scrollable>
        </div>
    );

    const renderRoutesList = () => (
        <>
            {/* Stats Summary */}
            <div className={styles.statsRow}>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${styles.statInfo}`}>
                        {enabledRouteCount} / {routes.length}
                    </span>
                    <span className={styles.statLabel}>{t("Stats.SelectedLines", "Selected Lines")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${styles.statGood}`}>{enabledStopCount}</span>
                    <span className={styles.statLabel}>{t("Stats.ActiveStops", "Active Stops")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={styles.statValue}>{t("Stats.DistanceKm", "{0} km", totalDistanceKm)}</span>
                    <span className={styles.statLabel}>{t("Stats.Coverage", "Coverage")}</span>
                </div>
                <div className={styles.statItem}>
                    <span className={`${styles.statValue} ${networkStats.Issues === 0 ? styles.statGood : styles.statWarn}`}>
                        {networkStats.Issues}
                    </span>
                    <span className={styles.statLabel}>{t("Stats.Issues", "Issues")}</span>
                </div>
            </div>

            <div className={styles.section}>
                {renderDistrictSelector(t("District.Hint.Current", "Currently scoped district for planned lines"))}

                {/* Actions Toolbar */}
                <div className={styles.actionToolbar}>
                    <Tooltip tooltip={t("Action.NewPlan.Tooltip", "Calculate an alternative layout with different corridor pairings")}>
                        <button
                            type="button"
                            className={styles.actionBtn}
                            onClick={handleNewPlan}
                            disabled={planStatus === "planning" || planStatus === "building"}
                        >
                            {t("Action.NewPlan", "New Plan")}
                        </button>
                    </Tooltip>

                    <Tooltip tooltip={t("Action.Discard.Tooltip", "Discard current plan without placing any entities")}>
                        <button
                            type="button"
                            className={styles.actionBtn}
                            onClick={handleDiscard}
                            disabled={planStatus === "planning" || planStatus === "building"}
                        >
                            {t("Action.Discard", "Discard")}
                        </button>
                    </Tooltip>

                    <Tooltip tooltip={t("Action.Build.Tooltip", "Construct only the enabled routes and checked stops")}>
                        <button
                            type="button"
                            className={styles.buildBtn}
                            onClick={handleBuildSelected}
                            disabled={enabledRouteCount === 0 || enabledStopCount === 0 || planStatus === "planning" || planStatus === "building"}
                        >
                            {planStatus === "building" ? t("Action.Building", "Building...") : planStatus === "planning" ? t("Action.Planning", "Planning...") : t("Action.BuildSelected", "Build Selected ({0})", enabledRouteCount)}
                        </button>
                    </Tooltip>
                </div>
            </div>

            {renderFleetSummaryBanner()}

            {(planStatus === "planning" || planStatus === "building") ? (
                <div className={styles.progressBanner}>
                    <div className={styles.progressHeader}>
                        <span className={styles.progressStatusText}>
                            {statusMessage || (planStatus === "planning"
                                ? t("Progress.Planning", "Analyzing road network and calculating transit corridors...")
                                : t("Progress.Building", "Building transit network..."))}
                        </span>
                        <span className={styles.progressPercent}>{Math.round(buildProgress * 100)}%</span>
                    </div>
                    <div className={styles.progressBar}>
                        <div
                            className={styles.progressBarFill}
                            style={{ width: `${Math.max(4, Math.min(100, Math.round(buildProgress * 100)))}%` }}
                        />
                    </div>
                </div>
            ) : statusMessage ? (
                <div className={`${styles.statusBanner} ${diagnostics && !diagnostics.CanPlan ? styles.warnBanner : ""}`}>{statusMessage}</div>
            ) : null}

            {/* Scrollable Routes List */}
            <Scrollable vertical trackVisibility="always" key="lines-scroll" className={styles.scrollable}>
                <div className={styles.routeList}>
                    {renderNetworkHealthCard()}
                    {routes.map(route => {
                        const isExpanded = !!expandedRoutes[route.id];
                        const routeStops = Array.isArray(route.stops) ? route.stops : [];
                        const activeStops = routeStops.filter(s => s && s.enabled).length;

                        return (
                            <div
                                key={route.id}
                                className={`${styles.routeCard} ${!route.enabled ? styles.disabled : ""}`}
                                onMouseEnter={() => trigger("autoBusLines", "hoverRoute", route.id)}
                                onMouseLeave={() => trigger("autoBusLines", "hoverRoute", 0)}
                            >
                                <div
                                    className={styles.routeHeader}
                                    onClick={() => toggleExpand(route.id)}
                                >
                                    <Checkbox
                                        isChecked={route.enabled}
                                        onValueToggle={() => handleToggleRoute(route.id, route.enabled)}
                                    />
                                    <div
                                        className={styles.colorBar}
                                        style={{ backgroundColor: route.color }}
                                    />
                                    <div className={styles.routeInfo}>
                                        <span className={styles.routeName}>{route.name}</span>
                                        <span className={styles.routeSub}>
                                            {t("Route.Summary", "{0} stops · {1} km", activeStops, route.lengthKm)}
                                        </span>
                                    </div>
                                    <button
                                        type="button"
                                        className={styles.expandBtn}
                                        onClick={(e) => {
                                            e.stopPropagation();
                                            toggleExpand(route.id);
                                        }}
                                    >
                                        <Icon
                                            src="Media/Glyphs/FilledArrowRight.svg"
                                            className={`${styles.expandIcon} ${isExpanded ? styles.expanded : ""}`}
                                            tinted={true}
                                        />
                                    </button>
                                </div>

                                {isExpanded && (
                                    <div className={styles.stopList}>
                                        {routeStops.map(stop => (
                                            <div
                                                key={stop.index}
                                                className={`${styles.stopRow} ${!stop.enabled || !route.enabled ? styles.disabled : ""}`}
                                                onMouseEnter={() => trigger("autoBusLines", "hoverStop", route.id, stop.index)}
                                                onMouseLeave={() => trigger("autoBusLines", "hoverStop", 0, -1)}
                                            >
                                                <Checkbox
                                                    isChecked={stop.enabled}
                                                    onValueToggle={() => handleToggleStop(route.id, stop.index, stop.enabled)}
                                                />
                                                <span className={styles.stopIndex}>#{stop.index}</span>
                                                <span className={styles.stopName}>{stop.name}</span>
                                                {stop.isStationBay && (
                                                    <span className={`${styles.stopTag} ${styles.stationBay}`}>{t("Stop.Terminal", "Terminal")}</span>
                                                )}
                                                {stop.isPreExisting && !stop.isStationBay && (
                                                    <span className={`${styles.stopTag} ${styles.existing}`}>{t("Stop.Existing", "Existing")}</span>
                                                )}
                                                <Tooltip tooltip={t("Stop.Focus", "Center camera on stop")}>
                                                    <Button
                                                        variant="icon"
                                                        className={styles.focusBtn}
                                                        onSelect={() => handleFocusStop(stop)}
                                                    >
                                                        <Icon
                                                            src="Media/Game/Icons/MapMarker.svg"
                                                            className={styles.focusIcon}
                                                            tinted={true}
                                                        />
                                                    </Button>
                                                </Tooltip>
                                            </div>
                                        ))}
                                    </div>
                                )}
                            </div>
                        );
                    })}
                </div>
            </Scrollable>
        </>
    );

    return (
        <>
            <div
                className={styles.panel}
                style={{ left: `${position.x}px`, top: `${position.y}px` }}
            >
                {headerContent}
                <div className={styles.tabBar}>
                    <button
                        type="button"
                        className={`${styles.tabBtn} ${activeTab === "lines" ? styles.tabActive : ""}`}
                        onClick={() => setActiveTab("lines")}
                    >
                        {t("Tab.Lines", "Lines")}
                    </button>
                    <button
                        type="button"
                        className={`${styles.tabBtn} ${activeTab === "stops" ? styles.tabActive : ""}`}
                        onClick={() => setActiveTab("stops")}
                    >
                        {t("Tab.Stops", "Stops")}
                    </button>
                    <button
                        type="button"
                        className={`${styles.tabBtn} ${activeTab === "settings" ? styles.tabActive : ""}`}
                        onClick={() => setActiveTab("settings")}
                    >
                        {t("Tab.Settings", "Settings")}
                    </button>
                </div>
                <div className={styles.container}>
                    <ErrorBoundary errorTitle={t("Error.Title", "UI Render Error")} retryLabel={t("Error.Retry", "Retry")}>
                        {activeTab === "settings" ? (
                            renderSettings()
                        ) : activeTab === "stops" ? (
                            renderStopsGenerator()
                        ) : routes.length === 0 ? (
                            renderEmptyPlanState()
                        ) : (
                            renderRoutesList()
                        )}
                    </ErrorBoundary>
                </div>
            </div>

        {confirmDialog && (
            <Portal>
                <div style={{ position: "fixed", top: 0, left: 0, width: "100vw", height: "100vh", zIndex: 100000, pointerEvents: "auto" }}>
                    <ConfirmationDialog
                        title={confirmDialog.title}
                        message={confirmDialog.message}
                        confirm={t("Dialog.Confirm", "Confirm")}
                        cancel={t("Dialog.Cancel", "Cancel")}
                        cancellable={true}
                        dismissible={true}
                        zIndex={100000}
                        onConfirm={() => {
                            const act = confirmDialog.action;
                            setConfirmDialog(null);
                            act();
                        }}
                        onCancel={() => {
                            setConfirmDialog(null);
                        }}
                    />
                </div>
            </Portal>
        )}
        </>
    );
};
