import { useId, type ComponentProps } from 'react';
import { cn } from './cn';

interface TextFieldProps extends Omit<ComponentProps<'input'>, 'id' | 'aria-describedby' | 'aria-invalid'> {
  /** Etichetta visibile (già tradotta). */
  label: string;
  /** Aiuto sempre visibile (es. lunghezza minima), collegato al campo con `aria-describedby`. */
  hint?: string;
  /** Errore del campo (già tradotto): segna il campo come non valido e lo annuncia. */
  error?: string;
  /** Testo di un messaggio del modulo da collegare al campo (es. errore generico dell'accesso). */
  describedByIds?: readonly string[];
  /** Segna il campo come non valido anche senza un errore proprio (l'errore è di un gruppo di campi, collegato con `describedByIds`). */
  invalid?: boolean;
}

/**
 * Campo di testo con etichetta, aiuto ed errore associati (`label[for]`, `aria-describedby`, `aria-invalid`).
 * Bersaglio di almeno 44 px e testo da 16 px (sotto i 16 px iOS ingrandisce la pagina al focus).
 */
export function TextField({ label, hint, error, describedByIds = [], invalid = false, className, ...rest }: TextFieldProps) {
  const id = useId();
  const hintId = `${id}-hint`;
  const errorId = `${id}-error`;
  const describedBy = [...(hint ? [hintId] : []), ...(error ? [errorId] : []), ...describedByIds].join(' ');
  return (
    <div className="flex min-w-0 flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input
        id={id}
        aria-describedby={describedBy || undefined}
        aria-invalid={error || invalid ? true : undefined}
        className={cn(
          'min-h-11 w-full min-w-0 rounded-lg border bg-surface px-3 text-base text-foreground',
          'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent',
          error || invalid ? 'border-danger' : 'border-border',
          className,
        )}
        {...rest}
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
