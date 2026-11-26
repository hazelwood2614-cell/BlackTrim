import { useCallback, useEffect, useRef, useState } from "react";
import type { KeyboardEvent as ReactKeyboardEvent } from "react";
import { createPortal } from "react-dom";

export interface TutorialStep {
  heading: string;
  body: string;
  details?: string[];
}

export interface TutorialItem {
  id: string;
  title: string;
  description: string;
  steps: TutorialStep[];
}

interface TutorialDropdownProps {
  label: string;
  tutorials: TutorialItem[];
}

export function TutorialDropdown({ label, tutorials }: TutorialDropdownProps) {
  const [isOpen, setIsOpen] = useState(false);
  const [activeTutorial, setActiveTutorial] = useState<TutorialItem | null>(null);
  const rootRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (!isOpen) return;

    const closeOnOutsidePointer = (event: PointerEvent) => {
      if (!rootRef.current?.contains(event.target as Node)) setIsOpen(false);
    };
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      setIsOpen(false);
      triggerRef.current?.focus();
    };

    document.addEventListener("pointerdown", closeOnOutsidePointer);
    document.addEventListener("keydown", closeOnEscape);
    rootRef.current?.querySelector<HTMLElement>('[role="menuitem"]')?.focus();

    return () => {
      document.removeEventListener("pointerdown", closeOnOutsidePointer);
      document.removeEventListener("keydown", closeOnEscape);
    };
  }, [isOpen]);

  function moveMenuFocus(event: ReactKeyboardEvent<HTMLDivElement>) {
    if (!["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) return;
    const items = Array.from(
      rootRef.current?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? []
    );
    if (!items.length) return;

    event.preventDefault();
    const currentIndex = items.indexOf(document.activeElement as HTMLElement);
    const nextIndex = event.key === "Home"
      ? 0
      : event.key === "End"
        ? items.length - 1
        : (currentIndex + (event.key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
    items[nextIndex]?.focus();
  }

  function selectTutorial(tutorial: TutorialItem) {
    setIsOpen(false);
    setActiveTutorial(tutorial);
  }

  const closeTutorial = useCallback(() => {
    setActiveTutorial(null);
    triggerRef.current?.focus();
  }, []);

  return (
    <div className="tutorial-dropdown" ref={rootRef}>
      <button
        ref={triggerRef}
        type="button"
        className="tutorial-trigger"
        aria-haspopup="menu"
        aria-expanded={isOpen}
        onClick={() => setIsOpen((open) => !open)}
      >
        <span>{label}</span>
        <span className={`tutorial-chevron${isOpen ? " is-open" : ""}`} aria-hidden="true">
          ▾
        </span>
      </button>

      {isOpen && (
        <div className="tutorial-menu" role="menu" aria-label={`${label} guides`} onKeyDown={moveMenuFocus}>
          {tutorials.map((tutorial) => (
            <button
              key={tutorial.id}
              type="button"
              className="tutorial-menu-item"
              role="menuitem"
              onClick={() => selectTutorial(tutorial)}
            >
              <span className="tutorial-menu-title">{tutorial.title}</span>
              <span className="tutorial-menu-description">{tutorial.description}</span>
            </button>
          ))}
        </div>
      )}

      {activeTutorial && (
        <TutorialModal tutorial={activeTutorial} onClose={closeTutorial} />
      )}
    </div>
  );
}

interface TutorialModalProps {
  tutorial: TutorialItem;
  onClose: () => void;
}

function TutorialModal({ tutorial, onClose }: TutorialModalProps) {
  const [stepIndex, setStepIndex] = useState(0);
  const closeButtonRef = useRef<HTMLButtonElement>(null);
  const step = tutorial.steps[stepIndex];
  const dialogTitleId = `tutorial-title-${tutorial.id}`;
  const dialogDescriptionId = `tutorial-step-${tutorial.id}`;

  useEffect(() => {
    const previouslyFocused = document.activeElement as HTMLElement | null;
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    closeButtonRef.current?.focus();

    const handleDialogKeys = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        event.preventDefault();
        onClose();
        return;
      }

      if (event.key !== "Tab") return;
      const focusable = Array.from(
        document.querySelectorAll<HTMLElement>(
          ".tutorial-dialog button:not(:disabled), .tutorial-dialog a[href], .tutorial-dialog [tabindex]:not([tabindex='-1'])"
        )
      ).filter((element) => !element.hasAttribute("disabled"));
      if (!focusable.length) return;

      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      }
    };

    document.addEventListener("keydown", handleDialogKeys);
    return () => {
      document.removeEventListener("keydown", handleDialogKeys);
      document.body.style.overflow = previousOverflow;
      if (previouslyFocused?.isConnected) previouslyFocused.focus();
    };
  }, [onClose]);

  return createPortal(
    <div
      className="tutorial-modal-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <section
        className="tutorial-dialog"
        role="dialog"
        aria-modal="true"
        aria-labelledby={dialogTitleId}
        aria-describedby={dialogDescriptionId}
      >
        <div className="tutorial-dialog-topline">
          <span className="tutorial-dialog-kicker">BLACKTRIM GUIDE</span>
          <button
            ref={closeButtonRef}
            type="button"
            className="tutorial-close-button"
            onClick={onClose}
            aria-label="Close tutorial"
          >
            ×
          </button>
        </div>

        <h2 id={dialogTitleId}>{tutorial.title}</h2>
        <p className="tutorial-dialog-intro">{tutorial.description}</p>

        <div className="tutorial-progress-row" aria-live="polite">
          <span>Step {stepIndex + 1} of {tutorial.steps.length}</span>
          <div className="tutorial-progress-track" aria-hidden="true">
            <span style={{ width: `${((stepIndex + 1) / tutorial.steps.length) * 100}%` }} />
          </div>
        </div>

        <div className="tutorial-step-content" id={dialogDescriptionId}>
          <span className="tutorial-step-number">{String(stepIndex + 1).padStart(2, "0")}</span>
          <div>
            <h3>{step.heading}</h3>
            <p>{step.body}</p>
            {step.details && (
              <ul>
                {step.details.map((detail) => <li key={detail}>{detail}</li>)}
              </ul>
            )}
          </div>
        </div>

        <div className="tutorial-dialog-actions">
          <button
            type="button"
            className="tutorial-secondary-button"
            onClick={() => setStepIndex((index) => Math.max(0, index - 1))}
            disabled={stepIndex === 0}
          >
            Previous
          </button>
          <div className="tutorial-forward-actions">
            {stepIndex < tutorial.steps.length - 1 ? (
              <button
                type="button"
                className="tutorial-primary-button"
                onClick={() => setStepIndex((index) => Math.min(tutorial.steps.length - 1, index + 1))}
              >
                Next
              </button>
            ) : (
              <button type="button" className="tutorial-primary-button" onClick={onClose}>
                Finish
              </button>
            )}
          </div>
        </div>
      </section>
    </div>,
    document.body
  );
}
