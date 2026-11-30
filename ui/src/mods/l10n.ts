import { useLocalization } from "cs2/l10n";

/**
 * Translation helper for the Auto Bus Lines UI.
 *
 * Strings live in the mod's l10n/<locale>.json files (registered from C#) under
 * "AutoBusLines.UI.<key>". The English text passed here is used as a fallback
 * when a key is missing. Placeholders {0}, {1}... are replaced by the extra args.
 */
export type TFunc = (key: string, fallback: string, ...args: Array<string | number>) => string;

export const formatString = (text: string, args: Array<string | number>): string =>
    args.length === 0 ? text : text.replace(/\{(\d+)\}/g, (m, i) => (args[Number(i)] !== undefined ? String(args[Number(i)]) : m));

export const useT = (): TFunc => {
    const { translate } = useLocalization();
    return (key, fallback, ...args) => formatString(translate("AutoBusLines.UI." + key, fallback) || fallback, args);
};
