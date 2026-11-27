import { describe, expect, it } from 'vitest';
import { problemCode } from './problem';

describe('problemCode', () => {
  it('estrae il codice dal `type` urn:metrica:problem:<codice>', () => {
    expect(problemCode({ type: 'urn:metrica:problem:email-in-use', title: 'x' })).toBe('email-in-use');
    expect(problemCode({ type: 'urn:metrica:problem:rate-limited' })).toBe('rate-limited');
  });

  it.each([
    ['codice sconosciuto', { type: 'urn:metrica:problem:qualcosa-di-nuovo' }],
    ['prefisso diverso', { type: 'urn:altro:problem:email-in-use' }],
    ['type non stringa', { type: 5 }],
    ['senza type', { title: 'solo titolo' }],
    ['null', null],
    ['stringa', 'email-in-use'],
    ['undefined', undefined],
  ])('restituisce undefined per: %s', (_name, body) => {
    expect(problemCode(body)).toBeUndefined();
  });
});
