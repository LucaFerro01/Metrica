using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;
using FormulaProposal = Metrica.Analytics.Formulas.ThresholdProposal;

namespace Metrica.Analytics;

/// <summary>
/// Genera e aggiorna le proposte di soglia dell'utente (FTP, FC massima osservata; REQ-008, DEC-016) dai dati gia' salvati e applica
/// l'esito di <see cref="ThresholdProposals.DecideProposal"/> a <c>threshold_proposals</c>. Gira nella transazione del chiamante.
/// </summary>
/// <remarks>
/// <para><b>Dati.</b> FTP: i record <c>power</c>/<c>20min</c> dell'utente (<c>best_efforts</c>, con il giorno UTC dell'attivita') negli ultimi
/// 90 giorni rispetto a "oggi" (orologio iniettato). FC massima: il massimo per attivita', cioe' <c>max_heart_rate</c> della sintesi e, solo
/// se manca, il massimo valido (30-240 bpm) dello stream calcolato dal database senza leggere gli array; il valore e' quindi lo stesso
/// per qualunque attivita' sia stata appena calcolata (nessun "sfarfallio" dell'hash). La soglia in vigore (<c>current*</c>) e' quella
/// del profilo a oggi (DEC-015).</para>
/// <para><b>Esito.</b> Inserimento con upsert per (<c>user_id</c>, <c>kind</c>, <c>basis_hash</c>): un hash tornato <c>superseded</c> si
/// rimette <c>pending</c>, un <c>rejected</c> o <c>confirmed</c> non si tocca. Le proposte <c>pending</c> dello stesso tipo che non
/// corrispondono piu' ai dati diventano <c>superseded</c>: per un nuovo candidato (<c>SupersedeAndInsert</c>), per un candidato gia'
/// rifiutato, e quando non c'e' alcun candidato (soglia ora coincidente con la stima, dati non piu' sufficienti, ad esempio dopo una
/// cancellazione). La <c>basis</c> e' un oggetto JSON con i codici <c>chiave=valore</c> della spiegazione: nessun testo libero.</para>
/// <para><b>Concorrenza e ordine dei lock (per T14).</b> Ordine fisso: prima il blocco del chiamante per (utente, fonte), poi, qui in
/// <see cref="UpdateAsync"/>, il blocco di transazione per utente delle proposte
/// (<c>pg_advisory_xact_lock(hashtextextended('analytics:proposals:' || utente, 0))</c>), rilasciato al commit/rollback. Chi calcola o
/// cancella un'attivita' e poi aggiorna le proposte deve rispettare questo ordine (mai il blocco per utente prima di quello per fonte).
/// Le proposte sono dell'utente: due fonti diverse le aggiornerebbero insieme e potrebbero lasciare due <c>pending</c> dello stesso
/// tipo; il blocco per utente rende l'aggiornamento seriale, cosi' ognuno vede il commit dell'altro. L'inserimento resta un
/// <c>INSERT ... ON CONFLICT</c> e le transizioni di stato sono condizionate allo stato letto: una proposta decisa nel frattempo
/// dall'atleta non viene sovrascritta. Nel ramo <c>NoChange</c> le <c>pending</c> con altra base vengono comunque rese <c>superseded</c>
/// (ripara anche stati gia' inconsistenti).</para>
/// <para><b>Costo.</b> <see cref="ObservedHeartRatesAsync"/> rilegge la FC massima di tutte le attivita' dell'utente a ogni calcolo: in
/// una ripubblicazione massiva (N attivita') il costo aggregato e' O(N^2). Noto e accettato per ora; da ottimizzare se serve.</para>
/// Contiene dati sulla salute: nessun log.
/// </remarks>
internal static class ThresholdProposalUpdater
{
    public static async Task UpdateAsync(AnalyticsDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        // Seriale per utente (dopo il blocco (utente, fonte) del chiamante): vedi le note sulla concorrenza.
        var lockKey = "analytics:proposals:" + userId.ToString("N");
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var values = await db.ProfileValues.AsNoTracking()
            .Where(v => v.UserId == userId && (v.Kind == ProfileKinds.Ftp || v.Kind == ProfileKinds.HeartRateMax))
            .ToListAsync(ct);
        var profile = ProfileInForce.Resolve(values, today);

        // FTP dai record a 20 minuti degli ultimi 90 giorni (la libreria filtra con precisione; qui si limita solo la lettura).
        var since = now.AddDays(-(Estimates.FtpWindowDays + 1));
        var efforts = await (
            from b in db.BestEfforts.AsNoTracking()
            join a in db.Activities.AsNoTracking() on b.ActivityId equals a.Id
            where b.UserId == userId && b.Kind == RecordKinds.Power && b.WindowKey == "20min" && a.StartTime >= since
            select new { a.Id, a.StartTime, b.Value }).ToListAsync(ct);
        var records = efforts.Select(e => new PowerRecord(e.Id, DateOnly.FromDateTime(e.StartTime.UtcDateTime), e.Value)).ToList();
        var ftpCandidate = ThresholdProposals.ProposeFtp(Estimates.FtpEstimate(records, today), profile.Number(ProfileKinds.Ftp));
        await ApplyAsync(db, userId, ProposalKinds.Ftp, ftpCandidate, now, ct);

        var observed = await ObservedHeartRatesAsync(db, userId, ct);
        var hrCandidate = ThresholdProposals.ProposeMaxHeartRate(observed, profile.Number(ProfileKinds.HeartRateMax));
        await ApplyAsync(db, userId, ProposalKinds.HeartRateMax, hrCandidate, now, ct);
    }

    private sealed class HeartRateRow
    {
        public Guid Id { get; set; }

        public DateTimeOffset StartTime { get; set; }

        public double Value { get; set; }
    }

    private static async Task<List<ObservedHeartRate>> ObservedHeartRatesAsync(AnalyticsDbContext db, Guid userId, CancellationToken ct)
    {
        // COALESCE valuta il massimo dallo stream solo per le attivita' senza FC massima nella sintesi.
        var rows = await db.Database.SqlQuery<HeartRateRow>(
            $"""
            SELECT id, start_time,
                   COALESCE(max_heart_rate, (SELECT max(x) FROM unnest(heart_rate) AS x WHERE x BETWEEN 30 AND 240)) AS value
            FROM analytics.activities
            WHERE user_id = {userId} AND (max_heart_rate IS NOT NULL OR heart_rate IS NOT NULL)
            """).ToListAsync(ct);
        return [.. rows.Select(r => new ObservedHeartRate(r.Id, DateOnly.FromDateTime(r.StartTime.UtcDateTime), r.Value))];
    }

    private static async Task ApplyAsync(
        AnalyticsDbContext db, Guid userId, string kind, MetricResult<FormulaProposal> candidate, DateTimeOffset now, CancellationToken ct)
    {
        var stored = await db.ThresholdProposals.AsNoTracking()
            .Where(p => p.UserId == userId && p.Kind == kind)
            .Select(p => new { p.BasisHash, p.Status })
            .ToListAsync(ct);
        var pendingHashes = stored.Where(s => s.Status == ProposalStatuses.Pending).Select(s => s.BasisHash).ToList();

        if (candidate.IsOmitted)
        {
            // Nessun candidato (soglia ora coincidente con la stima, dati non piu' sufficienti): le proposte in attesa non hanno piu' una base.
            await SupersedeAsync(db, userId, kind, pendingHashes, now, ct);
            return;
        }

        var proposal = candidate.Value!;
        var decision = ThresholdProposals.DecideProposal([.. stored.Select(s => new StoredProposal(s.BasisHash, s.Status))], proposal);
        switch (decision.Action)
        {
            case ProposalAction.NoChange:
                // Gia' presente: le pending con altra base non valgono piu' (ripara anche due pending preesistenti).
                await SupersedeAsync(db, userId, kind, [.. pendingHashes.Where(h => h != proposal.BasisHash)], now, ct);
                return;
            case ProposalAction.SkipRejected:
                // Stessi dati di un rifiuto: non si ripropone, ma quelle in attesa di altri dati non valgono piu'.
                await SupersedeAsync(db, userId, kind, pendingHashes, now, ct);
                return;
            default:
                await SupersedeAsync(db, userId, kind, decision.SupersedeBasisHashes, now, ct);
                await UpsertAsync(db, userId, proposal, now, ct);
                return;
        }
    }

    private static async Task SupersedeAsync(
        AnalyticsDbContext db, Guid userId, string kind, IReadOnlyList<string> basisHashes, DateTimeOffset now, CancellationToken ct)
    {
        if (basisHashes.Count == 0)
        {
            return;
        }

        string[] hashes = [.. basisHashes];
        await db.ThresholdProposals
            .Where(p => p.UserId == userId && p.Kind == kind && p.Status == ProposalStatuses.Pending && hashes.Contains(p.BasisHash))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProposalStatuses.Superseded).SetProperty(p => p.DecidedAt, now), ct);
    }

    private static async Task UpsertAsync(AnalyticsDbContext db, Guid userId, FormulaProposal proposal, DateTimeOffset now, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var basis = BasisJson(proposal);
        var instant = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);

        // Un hash tornato "superseded" si rimette in attesa; "pending", "confirmed" e "rejected" restano come sono.
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO analytics.threshold_proposals (id, user_id, kind, value_number, basis, basis_hash, confidence, status, created_at, decided_at)
            VALUES ({id}, {userId}, {proposal.Kind}, {proposal.Value}, {basis}::jsonb, {proposal.BasisHash}, {proposal.Confidence}, 'pending', {instant}, NULL)
            ON CONFLICT (user_id, kind, basis_hash) DO UPDATE
            SET value_number = EXCLUDED.value_number, basis = EXCLUDED.basis, confidence = EXCLUDED.confidence,
                status = 'pending', created_at = EXCLUDED.created_at, decided_at = NULL
            WHERE analytics.threshold_proposals.status = 'superseded'
            """,
            ct);
    }

    /// <summary>La spiegazione <c>chiave=valore;...</c> come oggetto JSON (numeri come numeri, il resto come testo) piu' la versione dell'algoritmo.</summary>
    private static string BasisJson(FormulaProposal proposal)
    {
        var basis = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var part in proposal.Explanation.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var text = part[(separator + 1)..];
            basis[part[..separator]] = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : text;
        }

        basis["algorithmVersion"] = proposal.AlgorithmVersion;
        return JsonSerializer.Serialize(basis);
    }
}
