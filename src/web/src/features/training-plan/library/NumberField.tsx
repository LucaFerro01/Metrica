import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { TextField } from '@/shared/ui';

interface NumberFieldProps {
  label: string;
  value: number | undefined;
  onChange: (value: number | undefined) => void;
  hint?: string;
  /** Errore del servizio per questo campo (già tradotto). */
  error?: string;
}

/** Testo come lo mostra il campo per un numero (senza notazione scientifica). */
const asText = (value: number | undefined): string => (value === undefined ? '' : String(value));

/**
 * Campo numerico: tiene il testo digitato (non si riscrive mentre si scrive, quindi «1.» o «0,» restano) e al documento passa il
 * numero oppure `undefined` se è vuoto o non è un numero (il servizio lo segnala `required`). Accetta la virgola decimale.
 */
export function NumberField({ label, value, onChange, hint, error }: NumberFieldProps) {
  const { t } = useTranslation();
  const [text, setText] = useState(asText(value));
  const parsed = text.trim() === '' ? undefined : Number(text.trim().replace(',', '.'));
  const typedValue = parsed !== undefined && Number.isFinite(parsed) ? parsed : undefined;
  // Se il documento cambia dall'esterno (ricarica, cambio di tipo) il testo si riallinea; mentre si scrive coincide già.
  if (value !== typedValue && text !== asText(value)) setText(asText(value));
  const notNumber = text.trim() !== '' && typedValue === undefined;
  return (
    <TextField
      label={label}
      inputMode="decimal"
      autoComplete="off"
      value={text}
      hint={hint}
      error={error ?? (notNumber ? t('trainingPlan.library.errors.notNumber') : undefined)}
      onChange={(event) => {
        const next = event.target.value;
        setText(next);
        const number = next.trim() === '' ? undefined : Number(next.trim().replace(',', '.'));
        onChange(number !== undefined && Number.isFinite(number) ? number : undefined);
      }}
    />
  );
}
