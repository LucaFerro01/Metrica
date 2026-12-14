import { useId, type ComponentProps } from 'react';
import { cn } from './cn';

interface SelectFieldProps extends Omit<ComponentProps<'select'>, 'id' | 'aria-describedby' | 'aria-invalid'> {
  /** Etichetta visibile (già tradotta). */
  label: string;
  /** Aiuto sempre visibile, collegato al campo con `aria-describedby`. */
  hint?: string;
  /** Errore del campo (già tradotto): segna il campo come non valido e lo annuncia. */
  error?: string;
}

/**
 * Elenco a discesa nativo con etichetta, aiuto ed errore associati (come `TextField`). Il controllo nativo dà tastiera e
 * selettore di sistema sul telefono; bersaglio di almeno 44 px e testo da 16 px.
 */
export function SelectField({ label, hint, error, className, children, ...rest }: SelectFieldProps) {
  const id = useId();
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const describedBy = [...(hint ? [hintId] : []), ...(error ? [errorId] : [])].join(' ');
  return (
    <div className="flex min-w-0 flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <select
        id={id}
        aria-describedby={describedBy || undefined}
        aria-invalid={error ? true : undefined}
        className={cn(
          'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 text-base text-foreground',
          'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
          error ? 'border-danger' : 'border-border',
          className,
        )}
        {...rest}
      >
        {children}
      </select>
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
