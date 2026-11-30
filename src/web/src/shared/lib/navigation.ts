/**
 * Navigazione a pagina intera verso `url` (esce dall'app a pagina singola: serve all'accesso, che passa dal gateway, e a
 * Strava). Sta in un modulo a parte perché i test lo sostituiscono: jsdom non sa navigare. Chi lo chiama deve aver già
 * validato `url` (percorso locale), vedi `features/auth`.
 */
export function assignLocation(url: string): void {
  window.location.assign(url);
}
