import { createContext, useContext } from 'react';
import type { WorkoutNode } from '../data/workoutDocument';

/** Errori per campo già tradotti, per percorso del servizio (`document.nodes[0].duration.value`). */
export type ErrorIndex = ReadonlyMap<string, string>;

export interface EditorContextValue {
  errors: ErrorIndex;
  /** Modifica la lista radice di un segmento (o del documento se `segment` è `undefined`). */
  edit: (segment: number | undefined, change: (nodes: WorkoutNode[]) => WorkoutNode[]) => void;
  /** Dopo uno spostamento o una rimozione il focus va all'elemento con questo `id` (se esiste). */
  focusLater: (id: string) => void;
  /** Annuncia un esito agli screen reader (regione live del modulo). */
  announce: (text: string) => void;
}

export const EditorContext = createContext<EditorContextValue | null>(null);

export function useEditor(): EditorContextValue {
  const value = useContext(EditorContext);
  if (!value) throw new Error('EditorContext mancante');
  return value;
}
