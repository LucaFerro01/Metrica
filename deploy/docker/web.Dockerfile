# Immagine di Caddy con il web di Metrica. Contesto: la radice del repository.
#   docker build -f deploy/docker/web.Dockerfile .

# Immagini di base fissate per tag e digest dell'indice multi-arch (REQ-005); si aggiornano come in service.Dockerfile,
# poi si rilancia deploy/tests/caddy.sh.
FROM docker.io/library/node:24.24.0-alpine@sha256:deb5d6677935319519001805859a80efb24b45a7e9e291f574809f3b938eba6f AS build
WORKDIR /src/web
# Stessa versione del campo packageManager di package.json.
RUN npm install -g pnpm@12.21.0
COPY src/web/package.json src/web/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile
COPY src/web/ ./
RUN pnpm run build

FROM docker.io/library/caddy:2.11.9-alpine@sha256:003a97808e781aa9f7e75cc2f43d34d461099031faf5e20faefb9f61126836f0
COPY deploy/caddy/Caddyfile /etc/caddy/Caddyfile
COPY --from=build /src/web/dist /srv
# Un volume nominato nuovo montato su /data eredita il proprietario.
RUN chown -R 1654:1654 /data /config
USER 1654:1654
