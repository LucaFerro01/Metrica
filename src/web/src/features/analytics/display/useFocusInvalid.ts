import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';

/**
 * Dopo una conferma non valida porta il focus sul primo campo segnato `aria-invalid` del contenitore, così chi usa la tastiera o uno
 * screen reader arriva dove deve correggere. `focusFirstInvalid()` si chiama dopo aver aggiornato gli errori.
 */
export function useFocusInvalid<T extends HTMLElement>(): { ref: RefObject<T | null>; focusFirstInvalid: () => void } {
  const ref = useRef<T>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    if (tick > 0) ref.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
  }, [tick]);
  const focusFirstInvalid = useCallback(() => setTick((current) => current + 1), []);
  return { ref, focusFirstInvalid };
}
