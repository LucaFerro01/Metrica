import { Settings } from 'lucide-react';
import { useCallback, useEffect, useId, useRef, useState, type KeyboardEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { buttonClassName, cn } from '@/shared/ui';
import { LanguageSwitch } from './LanguageSwitch';
import { ThemeToggle } from './ThemeToggle';

/** Durata di apertura/chiusura (ms): la chiusura smonta il pannello solo a transizione finita. */
const TRANSITION_MS = 180;

const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])';

function prefersReducedMotion(): boolean {
  return typeof window.matchMedia === 'function' && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

/**
 * Ingranaggio con il pannello delle impostazioni (tema e lingua) in un dialogo ancorato al pulsante.
 * Il pannello è `role="dialog"` modale: all'apertura il focus entra nel pannello, Tab lo percorre in cerchio,
 * Esc e il clic fuori chiudono e il focus torna all'ingranaggio. Apertura e chiusura sono una transizione di
 * scala e opacità con origine sull'ingranaggio (disattivata con `prefers-reduced-motion: reduce`).
 */
export function SettingsMenu() {
  const { t } = useTranslation();
  const panelId = useId();
  const titleId = useId();
  const [open, setOpen] = useState(false);
  const [mounted, setMounted] = useState(false);
  const [shown, setShown] = useState(false);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLDivElement>(null);
  const rootRef = useRef<HTMLDivElement>(null);

  const close = useCallback(() => {
    setOpen(false);
    setShown(false);
    if (prefersReducedMotion()) setMounted(false);
    buttonRef.current?.focus();
  }, []);

  // Apertura: il pannello viene montato con lo stato «nascosto» e un fotogramma dopo passa a «visibile».
  useEffect(() => {
    if (!open) return;
    panelRef.current?.querySelector<HTMLElement>(FOCUSABLE)?.focus();
    const frame = requestAnimationFrame(() => setShown(true));
    return () => cancelAnimationFrame(frame);
  }, [open]);

  // Chiusura con il movimento: smonta a transizione conclusa (con il movimento ridotto lo fa `close`).
  useEffect(() => {
    if (open || !mounted) return;
    const timer = setTimeout(() => setMounted(false), TRANSITION_MS);
    return () => clearTimeout(timer);
  }, [open, mounted]);

  // Esc, clic fuori e focus che sfugge (tecnologie assistive): solo mentre è aperto.
  useEffect(() => {
    if (!open) return;
    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        close();
      }
    };
    const onPointerDown = (event: PointerEvent) => {
      if (event.target instanceof Node && !rootRef.current?.contains(event.target)) close();
    };
    const onFocusIn = (event: FocusEvent) => {
      if (event.target instanceof Node && !rootRef.current?.contains(event.target)) {
        panelRef.current?.querySelector<HTMLElement>(FOCUSABLE)?.focus();
      }
    };
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('focusin', onFocusIn);
    return () => {
      document.removeEventListener('keydown', onKeyDown);
      document.removeEventListener('pointerdown', onPointerDown);
      document.removeEventListener('focusin', onFocusIn);
    };
  }, [open, close]);

  // Focus trap: da ultimo a primo controllo e viceversa.
  function trapTab(event: KeyboardEvent<HTMLDivElement>) {
    if (event.key !== 'Tab') return;
    const items = [...event.currentTarget.querySelectorAll<HTMLElement>(FOCUSABLE)];
    const first = items[0];
    const last = items[items.length - 1];
    if (!first || !last) return;
    if (event.shiftKey && document.activeElement === first) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault();
      first.focus();
    }
  }

  function toggle() {
    if (open) {
      close();
    } else {
      setMounted(true);
      setOpen(true);
    }
  }

  return (
    <div ref={rootRef} className="relative shrink-0">
      <button
        ref={buttonRef}
        type="button"
        aria-label={t('settings.label')}
        title={t('settings.label')}
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={toggle}
        className={buttonClassName('secondary', 'px-0')}
      >
        <Settings
          aria-hidden="true"
          className={cn('size-5 transition-transform duration-200 motion-reduce:transition-none', open && 'rotate-45')}
        />
      </button>
      {mounted ? (
        <div
          ref={panelRef}
          id={panelId}
          role="dialog"
          aria-modal="true"
          aria-labelledby={titleId}
          inert={!open}
          onKeyDown={trapTab}
          className={cn(
            'absolute top-full right-0 mt-2 w-72 max-w-[calc(100vw-2rem)] origin-top-right rounded-xl border border-border bg-surface p-4 shadow-lg',
            'transition duration-[180ms] ease-out motion-reduce:transition-none',
            shown ? 'scale-100 opacity-100' : 'pointer-events-none scale-90 opacity-0',
          )}
        >
          <p id={titleId} className="mb-3 text-sm font-semibold">
            {t('settings.title')}
          </p>
          <div className="flex flex-col gap-3">
            <div className="flex items-center justify-between gap-3">
              <span aria-hidden="true" className="text-sm text-muted">
                {t('theme.label')}
              </span>
              <ThemeToggle />
            </div>
            <div className="flex items-center justify-between gap-3">
              <span aria-hidden="true" className="text-sm text-muted">
                {t('language.label')}
              </span>
              <LanguageSwitch />
            </div>
          </div>
        </div>
      ) : null}
    </div>
  );
}
