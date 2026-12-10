// ── Clayzor application helpers ────────────────────────────────────────────────

/**
 * Устанавливает фокус на DOM-элемент как только он становится видимым.
 * Используется вместо Task.Delay + FocusAsync в Blazor-компонентах, чтобы не
 * зависеть от конкретной длительности CSS-анимации (например, открытия диалога).
 *
 * Механизм: через requestAnimationFrame опрашивает элемент до тех пор, пока
 * offsetParent !== null (элемент виден и не скрыт через display:none),
 * после чего вызывает .focus().
 *
 * @param {HTMLElement} element — ссылка на DOM-элемент (ElementReference из Blazor)
 */
window.clayFocusElement = function (element) {
    if (!element) return;

    const tryFocus = () => {
        if (element.offsetParent !== null || element.offsetWidth > 0) {
            element.focus();
        } else {
            requestAnimationFrame(tryFocus);
        }
    };

    requestAnimationFrame(tryFocus);
};


// MudEx keeps a dragged dialog at an absolute position. Clamp it after a viewport resize
// so the scrollable body and the action bar stay inside the new viewport.
let equipmentDialogResizeFrame = 0;
function fitEquipmentDialogsInViewport() {
    if (equipmentDialogResizeFrame) return;

    equipmentDialogResizeFrame = requestAnimationFrame(() => {
        equipmentDialogResizeFrame = 0;
        const margin = 12;
        for (const dialog of document.querySelectorAll(".mud-dialog.equipment-viewport-dialog")) {
            const style = getComputedStyle(dialog);
            if (style.position !== "absolute" && style.position !== "fixed") continue;
            const rect = dialog.getBoundingClientRect();
            const top = Math.max(margin, Math.min(rect.top, window.innerHeight - rect.height - margin));
            const left = Math.max(margin, Math.min(rect.left, window.innerWidth - rect.width - margin));
            if (top !== rect.top && Number.isFinite(parseFloat(style.top)))
                dialog.style.top = (parseFloat(style.top) + top - rect.top) + "px";
            if (left !== rect.left && Number.isFinite(parseFloat(style.left)))
                dialog.style.left = (parseFloat(style.left) + left - rect.left) + "px";
        }
    });
}
window.addEventListener("resize", fitEquipmentDialogsInViewport);
new MutationObserver(fitEquipmentDialogsInViewport).observe(document.documentElement, {
    attributes: true,
    attributeFilter: ["data-density"]
});

// Сохраняем адресата во всём документе, включая внутренние переходы Blazor.
const clayExpectedParentRefresh = new URLSearchParams(window.location?.search).get("_clayParentRefresh");

// Обновление родительского списка и закрытие legacy-совместимого popup формы модели.
window.clayModelEquipmentForm = {
    focusPartNumber(container) {
        container?.querySelector("input:not(:disabled):not([readonly])")?.focus();
    },

    async refreshOpener(requireScopedParent = false) {
        try {
            const opener = window.opener;
            if (!opener) return clayExpectedParentRefresh === null ? null : false;
            if (opener.closed) return false;
            const scoped = await opener.clayFormWindow?.refreshOpenedChild?.(window, clayExpectedParentRefresh);
            if (scoped != null) return scoped;
            if (requireScopedParent || clayExpectedParentRefresh !== null) return false;
            if (typeof opener.refresh !== "function") return null;
            const completion = opener.refresh();
            if (typeof completion?.then === "function") return (await completion) !== false;
            return completion === true;
        } catch (_) {
            // Ошибка может возникнуть непосредственно при вызове либо после запуска обновления.
            return false;
        }
    },

    close() {
        window.close();
        setTimeout(() => {
            if (!window.closed && window.history.length > 1) window.history.back();
        }, 100);
    },

    browseFile(elementId) {
        document.getElementById(elementId)?.click();
    }
};

window.claySimFmtn = {
    focusPrefix(fields) {
        fields?.querySelector("input")?.focus();
    },

    replaceUrl(url) {
        window.history.replaceState(window.history.state, "", url);
    }
};

window.clayNumPool = {
    focus(root, key) {
        const field = document.querySelector(root)?.querySelector(`[data-draft-key="${CSS.escape(key)}"]`);
        (field?.matches("input") ? field : field?.querySelector("input"))?.focus();
    },

    setSuccess() { window.returnValue = 1; }
};

window.clayLocationFact = {
    focusNotes(version) {
        const selector = `.location-fact-dialog [data-location-fact-dialog="${Number(version)}"] textarea`;
        let frames = 8;
        const focus = () => {
            const input = document.querySelector(selector);
            if (input) input.focus();
            else if (--frames > 0) requestAnimationFrame(focus);
        };
        requestAnimationFrame(focus);
    }
};

window.clayPhoneValidation = {
    focus(rootClass, field) {
        const root = document.querySelector(`.${CSS.escape(rootClass)}`);
        if (!root?.isConnected) return;
        const fieldNotice = field ? root.querySelector(`[data-tel-validation-field="${CSS.escape(field)}"]`) : null;
        const fieldRoot = fieldNotice?.closest(".clay-field-change, .phone-form-section");
        const usable = element => !element.disabled && !element.readOnly &&
            !element.closest("[inert], [aria-disabled='true']") && element.getClientRects().length > 0;
        const specific = Array.from(fieldRoot?.querySelectorAll("input, textarea, select, [role='combobox']") ?? []).find(usable);
        const invalid = Array.from(root.querySelectorAll("input[aria-invalid='true'], textarea[aria-invalid='true']"))
            .find(usable);
        (specific ?? invalid ?? root.querySelector("[data-tel-validation-summary]"))?.focus();
    }
};

window.claySlBl = {
    rememberUrl(url) {
        window.history.replaceState(window.history.state, "", url);
    }
};
