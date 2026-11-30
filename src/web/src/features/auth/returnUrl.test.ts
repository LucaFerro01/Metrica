import { describe, expect, it } from 'vitest';
import { bffLoginPath, safeIdentityReturnUrl, stravaLinkUrl, stravaStartUrl } from './returnUrl';

const AUTHORIZE = '/api/identity/connect/authorize';

describe('safeIdentityReturnUrl', () => {
  it.each([
    AUTHORIZE,
    `${AUTHORIZE}?client_id=metrica-gateway&state=abc`,
    `${AUTHORIZE}?redirect_uri=http%3A%2F%2Flocalhost%3A5173%2Fapi%2Fbff%2Fsignin-oidc&scope=openid%20offline_access`,
  ])('accetta il percorso di autorizzazione di identity (%s)', (value) => {
    expect(safeIdentityReturnUrl(value)).toBe(value);
  });

  it.each([
    ['protocol-relative', '//evil.example'],
    ['protocol-relative sul percorso di identity', `//evil.example${AUTHORIZE}`],
    ['barra rovesciata', '/\\evil.example'],
    ['barra rovesciata dopo il prefisso', `${AUTHORIZE}?x=\\evil`],
    ['indirizzo assoluto', `https://evil.example${AUTHORIZE}`],
    ['schema javascript', 'javascript:alert(1)'],
    ['schema data', 'data:text/html,<script>alert(1)</script>'],
    ['percorso locale ma non di identity', '/activities'],
    ['radice', '/'],
    ['prefisso di identity ma non il percorso di autorizzazione', '/api/identity/account/me'],
    ['uscita dal prefisso con ..', '/api/identity/../x'],
    ['uscita dal prefisso dopo il percorso di autorizzazione', `${AUTHORIZE}/../../x`],
    ['.. codificato in percentuale', '/api/identity/%2e%2e/x'],
    ['.. codificato in percentuale maiuscolo', '/api/identity/%2E%2E/x'],
    ['barra codificata', '/api/identity%2f..%2fx'],
    ['doppia barra codificata', '/%2f/evil.example'],
    ['barra rovesciata codificata', '/%5cevil.example'],
    ['percorso diverso con suffisso', `${AUTHORIZE}x`],
    ['frammento', `${AUTHORIZE}#frammento`],
    ['carattere di controllo (a capo)', `${AUTHORIZE}?a=1\nLocation: https://evil.example`],
    ['carattere di controllo (tabulazione)', `/\t/evil.example`],
    ['carattere di controllo (DEL)', `${AUTHORIZE}?a=\u007f`],
    ['spazio iniziale', ` ${AUTHORIZE}`],
    ['troppo lungo', `${AUTHORIZE}?q=${'a'.repeat(2100)}`],
    ['vuoto', ''],
    ['non una stringa (numero)', 5],
    ['non una stringa (array)', [AUTHORIZE]],
    ['assente', undefined],
  ])('scarta: %s', (_name, value) => {
    expect(safeIdentityReturnUrl(value)).toBeUndefined();
  });
});

describe('indirizzi di accesso e Strava', () => {
  it('bffLoginPath è un percorso locale con `next` codificato', () => {
    expect(bffLoginPath(undefined)).toBe('/api/bff/login');
    expect(bffLoginPath('/activities?page=2&sport=run')).toBe('/api/bff/login?next=%2Factivities%3Fpage%3D2%26sport%3Drun');
  });

  it('stravaStartUrl porta al login del gateway come returnUrl (codificato)', () => {
    expect(stravaStartUrl(undefined)).toBe('/api/identity/external/strava/start?returnUrl=%2Fapi%2Fbff%2Flogin');
    expect(stravaStartUrl('/upload')).toBe(
      '/api/identity/external/strava/start?returnUrl=%2Fapi%2Fbff%2Flogin%3Fnext%3D%252Fupload',
    );
  });

  it('stravaLinkUrl torna al profilo', () => {
    expect(stravaLinkUrl()).toBe('/api/identity/external/strava/link?returnUrl=%2Fprofilo');
  });
});
