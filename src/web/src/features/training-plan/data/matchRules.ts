// Valori del matching che il web dichiara all'utente (DEC-013, DEC-020): un solo punto, usato da tutti i testi. Sono quelli di partenza del
// servizio (`MatchingRules`); il servizio resta l'unico arbitro e in una spiegazione si preferiscono i valori che esso stesso restituisce.

/** Tolleranza di durata o distanza del matching automatico, in percentuale del previsto (DEC-013). */
export const MATCH_TOLERANCE_PERCENT = 30;

/** Giorni UTC entro cui un'attività si abbina a mano a un allenamento dello stesso sport (DEC-020). */
export const MANUAL_WINDOW_DAYS = 3;
