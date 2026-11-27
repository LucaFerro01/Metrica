import { describe, expect, it } from 'vitest';
import { sanitizeNext } from './next';

describe('sanitizeNext: solo percorsi locali', () => {
  it.each(['/', '/activities', '/activities?sport=run&page=2', '/activities/3f2504e0-4f89-41d3-9a0c-0305e82c3301', '/upload#x'])(
    'accetta %s',
    (value) => {
      expect(sanitizeNext(value)).toBe(value);
    },
  );

  it.each([
    ['assente', undefined],
    ['vuoto', ''],
    ['non stringa', 42],
    ['URL assoluto', 'https://evil.example/'],
    ['schema javascript', 'javascript:alert(1)'],
    ['protocol-relative', '//evil.example'],
    ['barra rovesciata', '/\\evil.example'],
    ['senza barra iniziale', 'activities'],
    ['carattere di controllo', '/activities\n/x'],
    ['tabulazione', '/\t/evil.example'],
    ['pagina di accesso (nessun giro)', '/accedi'],
    ['pagina di accesso con query', '/accedi?next=/upload'],
  ])('scarta %s', (_name, value) => {
    expect(sanitizeNext(value)).toBeUndefined();
  });
});
