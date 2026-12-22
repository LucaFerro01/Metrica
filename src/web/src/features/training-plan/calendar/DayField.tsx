import { useId, type Ref } from 'react';
import { cn } from '@/shared/ui';

// Selettore di data (giorno UTC `yyyy-MM-dd`) con etichetta, aiuto ed errore associati. Il controllo nativo dà tastiera e selettore di
// sistema; si può anche digitare la data. Limiti 2000-2100 come il servizio.

interface DayFieldProps {
  label: string;
  value: string;
  onChange: (value: string) => void;
  hint?: string;
  error?: string;
  inputRef?: Ref<HTMLInputElement>;
  /** Chiave con cui il focus si riporta su questo campo da codice (`data-focus`). */
  focusKey?: string;
}

export function DayField({ label, value, onChange, hint, error, inputRef, focusKey }: DayFieldProps) {
  const id = useId();
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const describedBy = [...(hint ? [hintId] : []), ...(error ? [errorId] : [])].join(' ');
  return (
    <div className="flex min-w-0 flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input
        id={id}
        ref={inputRef}
        type="date"
        data-focus={focusKey}
        min="2000-01-01"
        max="2100-12-31"
        value={value}
        aria-invalid={error ? true : undefined}
        aria-describedby={describedBy || undefined}
        onChange={(event) => onChange(event.target.value)}
        className={cn(
          'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 text-base text-foreground',
          'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
          error ? 'border-danger' : 'border-border',
        )}
      />
      {hint ? (
        <p id={hintId} className="text-sm text-muted">
          {hint}
        </p>
      ) : null}
      {error ? (
        <p id={errorId} role="alert" className="text-sm text-danger">
          {error}
        </p>
      ) : null}
    </div>
  );
}
