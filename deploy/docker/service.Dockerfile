# Immagine di un servizio .NET di Metrica. Contesto: la radice del repository.
#   docker build -f deploy/docker/service.Dockerfile \
#     --build-arg PROJECT=src/services/identity/src/Metrica.Identity/Metrica.Identity.csproj .
# Senza shell né curl: `healthcheck` e `migrate` sono sottocomandi dell'applicazione (DEC-015).

# Immagini di base fissate per tag e digest dell'indice multi-arch (REQ-005). Per aggiornarle: `docker pull <immagine:tag>`,
# poi `docker image inspect -f '{{index .RepoDigests 0}}' <immagine:tag>`, si riporta il digest qui e si rilancia
# deploy/tests/images.sh.
# SDK 11 (global.json) che pubblica per net10.0.
FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS build
ARG PROJECT
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/services/ src/services/
COPY src/shared/ src/shared/
RUN --mount=type=cache,id=metrica-nuget,target=/root/.nuget/packages \
    test -n "$PROJECT" \
    && dotnet publish "$PROJECT" -c Release -o /app -p:UseAppHost=false
# Nome fisso per l'ENTRYPOINT, che non espande gli argomenti di build. La cartella delle chiavi di Data Protection
# si prepara qui perché l'immagine finale non ha una shell. Il manifesto dei file statici dell'SDK Web non serve:
# nessun servizio ne espone.
RUN rm -f /app/*.staticwebassets.endpoints.json \
    && ln -s "$(basename "$PROJECT" .csproj).dll" /app/service.dll \
    && mkdir -p -m 700 /home-app/.aspnet/DataProtection-Keys

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8
WORKDIR /app
COPY --from=build /app ./
# Di proprietà dell'utente dell'applicazione: un volume nominato nuovo montato qui la eredita.
COPY --from=build --chown=$APP_UID:$APP_UID /home-app/ /home/app/
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/service.dll"]
