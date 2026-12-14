/* eslint-disable no-restricted-globals -- solo lettura, nei test, per provare che password e token non finiscono nel web storage */

/** Tutto ciò che c'è in `localStorage` e `sessionStorage`, come testo: serve ad asserire l'assenza di segreti. */
export function storedText(): string {
  return JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } });
}

/** Chiavi presenti nel web storage, per asserire che ci siano solo quelle attese. */
export function storedKeys(): { local: string[]; session: string[] } {
  return { local: Object.keys(localStorage), session: Object.keys(sessionStorage) };
}
