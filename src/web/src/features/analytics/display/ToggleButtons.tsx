import type { ReactNode } from 'react';
import { Button } from '@/shared/ui';

export interface ToggleOption<T extends string> {
  value: T;
  /** Nome accessibile (già tradotto); deve contenere il testo visibile. */
  label: string;
  /** Testo visibile del pulsante. */
  content: ReactNode;
}

interface ToggleButtonsProps<T extends string> {
  /** Nome accessibile del gruppo (già tradotto). */
  label: string;
  value: T;
  options: readonly ToggleOption<T>[];
  onChange: (value: T) => void;
}

/**
 * Gruppo di pulsanti mutuamente esclusivi (`role="group"`, `aria-pressed`) che VANNO A CAPO: su telefono le scelte non fanno
 * scorrere la pagina in orizzontale (a differenza di `SegmentedControl`, pensato per due o tre icone).
 */
export function ToggleButtons<T extends string>({ label, value, options, onChange }: ToggleButtonsProps<T>) {
  return (
    <div role="group" aria-label={label} className="flex min-w-0 flex-wrap gap-2">
      {options.map((option) => (
        <Button
          key={option.value}
          variant={option.value === value ? 'primary' : 'secondary'}
          aria-pressed={option.value === value}
          aria-label={option.label}
          onClick={() => onChange(option.value)}
        >
          {option.content}
        </Button>
      ))}
    </div>
  );
}
