import { useCallback } from "react";
import { useLocalization } from "cs2/l10n";

export type Translator = (key: string, fallback: string, ...args: Array<string | number>) => string;

const interpolate = (template: string, args: Array<string | number>): string => {
    if (args.length === 0) return template;
    return template.replace(/\{(\d+)\}/g, (token, index) => {
        const arg = args[Number(index)];
        return arg !== undefined ? String(arg) : token;
    });
};

export const useTranslation = (): Translator => {
    const { translate } = useLocalization();
    return useCallback((key, fallback, ...args) => {
        const localized = translate(`AutoBusLines.UI.${key}`, fallback);
        return interpolate(localized || fallback, args);
    }, [translate]);
};
