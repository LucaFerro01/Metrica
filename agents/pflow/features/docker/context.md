---
schema_version: 1
kind: feature
key: docker
title: "Docker e deploy sul server di casa"
branch: "feature/docker"
integration_branch: null
base_commit: null
workspace_mode: primary
status: implementation
created_at: 2026-12-28
---

# Docker e deploy sul server di casa

## Goal
Immagini dei servizi e compose per far girare Metrica sul server di casa

## Sessions
- 2026-12-28 — development initialized

## Requirements
[requirements.md](requirements.md): 25 requisiti e 6 scenari, scritti il 2026-12-28, approvati dall'utente il 2026-12-28; decisioni DEC-001…016 in [decisions.md](decisions.md).

## Plans
[plan.md](plan.md): T01…T11 in sequenza, approvato dall'utente il 2026-12-28. Ricognizione in [baseline.md](baseline.md).

## Task log
- 2026-12-28 — T01 completato (tier strong, revisione indipendente Approved; rinforzati due test deboli; ServiceDefaults 284/284, build `-warnaserror` pulita). Per T02: il delegato `migrate` riceve i servizi di uno scope; dopo un codice non nullo `Program.cs` fa solo `return`; cercare il valore sintetico anche nei log di EF Core e Npgsql.
- 2026-12-28 — T01 committato (`2782974`).
- 2026-12-28 — T02 completato (tier strong, revisione indipendente: un blocco nel codice di test, `HealthStub` sulle porte dei servizi, corretto insieme all'isolamento dell'ambiente di prova; secondo giro di revisione non eseguito). Suite dei sei servizi verdi (ingestion al secondo giro: un `NatsTimeoutException` una volta in `UploadErrorTests`), integrazione 113/113, build `-warnaserror` pulita. Accettato: con la stringa mancante l'uscita è diversa da 0 ma non necessariamente 1.
- 2026-12-28 — T02 committato (`43e0eb3`).
- 2026-12-28 — T03 completato (tier strong, revisione indipendente: un blocco sui test di `ForwardLimit` e cinque rilievi minori, tutti corretti; secondo giro di revisione non eseguito). Gateway 585/585, build `-warnaserror` pulita. Seguito fuori ambito: `identity` accetta ancora IPv4 abbreviati in `TrustedProxies`.
- 2026-12-28 — T04 completato (tier standard, revisione indipendente: un blocco sui tag mobili delle basi, ora fissate per digest, più rilievi minori corretti; secondo giro di revisione non eseguito). `images.sh` verde. Accettato: il log di EF senza database riporta server e nome del database (mai la password). Gli aggiornamenti delle basi sono manuali: da dire nella guida (T11).
- 2026-12-28 — T05 completato (tier strong, revisione indipendente: un blocco sul `Cache-Control` dei 404, corretto con i controlli della prova; secondo giro non eseguito). `caddy.sh` verde; non provato in Linux/CI né in un browser con API vera. Non richieste: intestazioni di sicurezza e HSTS sulla 443 (da decidere).
- 2026-12-28 — T06 completato (tier strong, revisione indipendente: nessun blocco; corretti il caso di password di sviluppo residue e i rilievi minori; secondo giro non eseguito). `secrets.sh` verde. CA con `nameConstraints` sui due nomi (provata con Caddy, curl, .NET; non su browser e telefoni).
- 2026-12-28 — T07 completato (tier strong, revisione indipendente: nessun blocco; corretti un falso verde sulla 8081 e tre punti; secondo giro non eseguito). `smoke.sh` verde su Docker Desktop, mai su Linux. Aggiunti rispetto al piano: contenitore `nats-init` (proprietario del volume), modifica a `.gitignore`. Non provati: chiamata https reale a Strava, IP reale del client, riavvio dell'host.
- 2026-12-29 — T08 completato (tier strong, revisione indipendente: un blocco sull'IP di Caddy occupabile da ngrok al riavvio, corretto e visto rosso; secondo giro non eseguito). `caddy.sh` e `smoke.sh` verdi. Deviazione dal piano: dominio e destinazione stanno in `ngrok.yml`, non in `prod.env`. Aggiunti `deploy/ngrok/` e l'ascolto di Caddy per rete. Mai avviato un tunnel reale.
- 2026-12-29 — T09 completato (tier strong, revisione indipendente: nessun blocco; corretti due difetti sulle interruzioni e i rilievi minori; secondo giro non eseguito). `backup.sh` di prova verde su Docker Desktop; permessi 0600/0700 e Linux mai provati. Il dump non include segreti, `ngrok.yml`, chiavi di Data Protection né NATS: si copiano a mano (DEC-009).
- 2026-12-29 — T10 completato (tier strong, revisione indipendente approvata; applicati due ritocchi sull'artifact). Workflow mai eseguito: si verifica solo dopo il push (REQ-023/024 non ancora provati).
- 2026-12-29 — T11 completato (tier standard, revisione indipendente: blocchi sulle variabili lette solo dall'ambiente, su un'affermazione di copertura e su `01-services.md`, corretti; secondo giro non eseguito). Guida non eseguita passo per passo.
- 2026-12-29 — Verifica finale: build `-warnaserror` pulita, 5514 test .NET, web 1728/1728 (2 timeout sotto carico, verdi da soli), cinque script di `deploy/tests/` verdi. Copertura in `coverage.md`. T10 e T11 non ancora committati.

## Step mode
- Mode: on
- Approved, not committed: none
- Excluded paths: none
