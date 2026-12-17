import { useEffect, type RefObject } from "react";

type InteractionState = {
  hasInteracted: boolean;
  hasBlurred: boolean;
};

function isFormControl(el: EventTarget | null): el is HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement {
  return (
    el instanceof HTMLInputElement ||
    el instanceof HTMLSelectElement ||
    el instanceof HTMLTextAreaElement
  );
}

function toggleErrorDescription(control: HTMLElement, shown: boolean): void {
  const errorId = control.dataset.error;
  if (!errorId) return;
  const existing = (control.getAttribute("aria-describedby") ?? "")
    .split(/\s+/)
    .filter((id) => id.length > 0 && id !== errorId);
  if (shown) existing.push(errorId);
  if (existing.length > 0) {
    control.setAttribute("aria-describedby", existing.join(" "));
  } else {
    control.removeAttribute("aria-describedby");
  }
}

/**
 * Synchronizes `:user-invalid` (with fallback for older/jsdom environments)
 * with `aria-invalid` and `aria-describedby` only after user interaction.
 */
export function useAccessibleForm(formRef: RefObject<HTMLFormElement | null>): void {
  useEffect(() => {
    const form = formRef.current;
    if (!form) return;

    const dirtyState = new WeakMap<HTMLElement, InteractionState>();
    const supportsUserInvalid = typeof CSS !== "undefined" && typeof CSS.supports === "function" && CSS.supports("selector(:user-invalid)");

    const controls = form.querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>(
      "input, select, textarea",
    );
    controls.forEach((control) => {
      if (!control.hasAttribute("aria-invalid")) {
        control.setAttribute("aria-invalid", "false");
      }
    });

    const syncControl = (control: HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement, forceShow = false) => {
      const state = dirtyState.get(control) ?? { hasInteracted: false, hasBlurred: false };
      let isUserInvalid = false;

      if (supportsUserInvalid) {
        try {
          isUserInvalid = control.matches(":user-invalid");
        } catch {
          isUserInvalid = false;
        }
      }

      if (!supportsUserInvalid || forceShow) {
        isUserInvalid = !control.validity.valid && (forceShow || (state.hasInteracted && state.hasBlurred));
      }

      control.classList.toggle("user-invalid-fallback", isUserInvalid);
      control.setAttribute("aria-invalid", isUserInvalid ? "true" : "false");
      toggleErrorDescription(control, isUserInvalid);
    };

    const onBlur = (event: Event) => {
      if (!isFormControl(event.target)) return;
      const state = dirtyState.get(event.target) ?? { hasInteracted: false, hasBlurred: false };
      state.hasBlurred = true;
      dirtyState.set(event.target, state);
      syncControl(event.target);
    };

    const onInput = (event: Event) => {
      if (!isFormControl(event.target)) return;
      const state = dirtyState.get(event.target) ?? { hasInteracted: false, hasBlurred: false };
      state.hasInteracted = true;
      dirtyState.set(event.target, state);
      if (event.target.getAttribute("aria-invalid") === "true" || state.hasBlurred) {
        syncControl(event.target);
      }
    };

    const onChange = (event: Event) => {
      if (!isFormControl(event.target)) return;
      dirtyState.set(event.target, { hasInteracted: true, hasBlurred: true });
      syncControl(event.target);
    };

    const onInvalid = (event: Event) => {
      if (!isFormControl(event.target)) return;
      dirtyState.set(event.target, { hasInteracted: true, hasBlurred: true });
      syncControl(event.target, true);
    };

    const onReset = () => {
      setTimeout(() => {
        form
          .querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>("input, select, textarea")
          .forEach((control) => {
            dirtyState.delete(control);
            control.classList.remove("user-invalid-fallback");
            control.setAttribute("aria-invalid", "false");
            toggleErrorDescription(control, false);
          });
      });
    };

    form.addEventListener("blur", onBlur, true);
    form.addEventListener("input", onInput);
    form.addEventListener("change", onChange, true);
    form.addEventListener("invalid", onInvalid, true);
    form.addEventListener("reset", onReset, true);

    return () => {
      form.removeEventListener("blur", onBlur, true);
      form.removeEventListener("input", onInput);
      form.removeEventListener("change", onChange, true);
      form.removeEventListener("invalid", onInvalid, true);
      form.removeEventListener("reset", onReset, true);
    };
  }, [formRef]);
}
