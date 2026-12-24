#!/usr/bin/env bash
# Publishes the Cloudflare Worker that serves Cloakroom at its custom domain. See README → Custom domain.
#   CLOAKROOM_API_ORIGIN=https://api.<environment>.azurecontainerapps.io deploy/cloudflare/deploy.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
origin="${CLOAKROOM_API_ORIGIN:?Set CLOAKROOM_API_ORIGIN to the api Container App address (az containerapp show -g <group> -n api --query properties.configuration.ingress.fqdn)}"
token_file="${CLOUDFLARE_TOKEN_FILE:-$HOME/.config/cloakroom/cloudflare-token}"

rm -rf "$here/dist"
cp -R "$here/../../src/web/wwwroot" "$here/dist"
cp "$here/_headers" "$here/dist/_headers"

cd "$here"
CLOUDFLARE_API_TOKEN="$(cat "$token_file")" npx --yes wrangler@4 deploy --var "ORIGIN:${origin%/}"

