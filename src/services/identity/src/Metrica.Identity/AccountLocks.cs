using Microsoft.EntityFrameworkCore;

namespace Metrica.Identity;

/// <summary>
/// Serializza le operazioni sullo stesso account con un blocco consultivo di PostgreSQL a livello di transazione
/// (<c>pg_advisory_xact_lock</c>), rilasciato al commit o al rollback. Serve a tre garanzie:
/// <list type="bullet">
/// <item>due registrazioni (o due aggiunte di credenziali) con la stessa email non arrivano mai a violare l'indice univoco: la
/// seconda vede l'email gia' scritta e risponde <c>email-in-use</c>, senza un errore di database nei log (Npgsql oscura il
/// <c>Detail</c> della violazione, che conterrebbe l'email, solo se la stringa di connessione non abilita
/// <c>Include Error Detail</c>: qui non ci si affida a quell'impostazione);</item>
/// <item>i tentativi di accesso falliti dello stesso utente si contano uno alla volta: letti in parallelo i contatori si
/// sovrascriverebbero e il blocco dopo 5 tentativi si aggirerebbe con richieste simultanee;</item>
/// <item>lo stesso vale per i tentativi errati sulla password attuale.</item>
/// </list>
/// L'ordine di acquisizione e' sempre utente poi email (mai il contrario): nessuna attesa circolare.
/// </summary>
internal static class AccountLocks
{
    public static string ForEmail(string normalizedEmail) => "identity:email:" + normalizedEmail;

    public static string ForUser(Guid userId) => "identity:user:" + userId.ToString("D");

    /// <summary>
    /// Un atleta Strava (T07): serializza le registrazioni e i collegamenti dello stesso atleta. Si prende DOPO il blocco
    /// dell'utente quando servono entrambi (utente, poi atleta; mai il contrario); nessun percorso prende email e atleta insieme.
    /// </summary>
    public static string ForStravaAthlete(long athleteId) => "identity:strava:" + athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// I token Strava di un utente: chi li rinnova (<see cref="StravaTokenService"/>) li tiene per tutta la chiamata a Strava, e chi li
    /// riscrive (accesso, collegamento, scollegamento) li prende per non sovrapporsi a un rinnovo in corso. E' l'ULTIMO blocco di
    /// ogni percorso (dopo utente e atleta, dove servono): il rinnovo prende solo questo, quindi nessuna attesa circolare.
    /// </summary>
    public static string ForStravaTokens(Guid userId) => "identity:strava-tokens:" + userId.ToString("D");

    /// <summary>Acquisisce il blocco nella transazione corrente del contesto (obbligatoria: senza, si rilascerebbe subito).</summary>
    public static async Task AcquireAsync(IdentityDbContext db, string key, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Il blocco consultivo richiede una transazione aperta.");
        }

        // Il valore e' un parametro: nessuna concatenazione di SQL e nessun valore nei log dei comandi.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }
}
