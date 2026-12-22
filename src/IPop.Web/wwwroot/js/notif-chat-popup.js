let _cleanup = null;

function computeFocused() {
    return document.visibilityState === "visible" && document.hasFocus();
}

export function isTabFocused() {
    return computeFocused();
}

export function watchTabFocus(dotNetRef) {
    unwatchTabFocus();
    let last = computeFocused();
    let disposed = false;

    const report = () => {
        if (disposed) return;
        const now = computeFocused();
        if (now === last) return;
        last = now;
        try {
            dotNetRef?.invokeMethodAsync?.("OnTabFocusChanged", now)?.catch?.(() => { });
        } catch {
            // Best-effort interop while circuit is shutting down.
        }
    };

    const later = () => setTimeout(report, 0);
    window.addEventListener("focus", report);
    window.addEventListener("blur", later);
    document.addEventListener("visibilitychange", report);

    _cleanup = () => {
        disposed = true;
        window.removeEventListener("focus", report);
        window.removeEventListener("blur", later);
        document.removeEventListener("visibilitychange", report);
    };

    return last;
}

export function unwatchTabFocus() {
    if (!_cleanup) return;
    try {
        _cleanup();
    } finally {
        _cleanup = null;
    }
}

export function focusElement(el) {
    try {
        el?.focus?.();
    } catch {
        // Ignore if element was detached before focus ran.
    }
}
