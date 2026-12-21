#!/bin/sh
set -eu
: "${SERVER_HOST:?}" "${SERVER_USER:?}" "${SSH_PRIVATE_KEY:?}"
stack="${CI_PROJECT_NAME}-main"
remote="$SERVER_USER@$SERVER_HOST"
directory="apps/$CI_PROJECT_NAME/main"

mkdir -p ~/.ssh
chmod 700 ~/.ssh
cp "$SSH_PRIVATE_KEY" ~/.ssh/id_ed25519
chmod 600 ~/.ssh/id_ed25519
ssh-keyscan -H "$SERVER_HOST" >> ~/.ssh/known_hosts

# Proxied domains resolve to the CDN. Verify the existing origin route over
# SSH and its public health endpoint before allowing a proxied redeploy.
getent ahosts "$SERVER_HOST" | awk '{print $1}' > server-addresses
if ! getent ahosts "$DOMAIN" | awk '{print $1}' | grep -Fxqf server-addresses; then
    route=$(ssh "$remote" "docker inspect -f '{{index .Config.Labels \"caddy\"}}' '${stack}-web'")
    if [ "$route" != "$DOMAIN" ]; then
        echo "No matching Caddy route on deployment host" >&2
        exit 1
    fi
    curl -fsS --max-time 15 -o /dev/null "https://$DOMAIN/healthz"
fi

ssh "$remote" "mkdir -p '$directory'"
# Compose reads these non-secret values again on later manual restarts.
printf 'CI_REGISTRY_IMAGE=%s\nSTACK_NAME=%s\nDOMAIN=%s\n' \
    "$CI_REGISTRY_IMAGE" "$stack" "$DOMAIN" > deploy/.env
scp deploy/docker-compose.yml deploy/.env "$remote:$directory/"

printf '%s' "$CI_REGISTRY_PASSWORD" | ssh "$remote" "
    set -eu
    cd '$directory'
    DOCKER_CONFIG=\$(mktemp -d)
    export DOCKER_CONFIG
    trap 'rm -rf \"\$DOCKER_CONFIG\"' EXIT
    docker login '$CI_REGISTRY' -u '$CI_REGISTRY_USER' --password-stdin
    docker compose -p '$stack' pull
    docker compose -p '$stack' up -d --force-recreate --wait --wait-timeout 120
    docker compose -p '$stack' ps
    docker image prune -f
"

curl --fail --silent --show-error --output /dev/null \
    --connect-timeout 5 --max-time 10 \
    --retry 12 --retry-delay 5 --retry-max-time 90 --retry-all-errors \
    "https://$DOMAIN/"
