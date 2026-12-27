#!/usr/bin/env bash
# Installs a released version of the TacticalLink server. It is the only command that the key of GitHub Actions can run.
# ci-setup.sh copies it to /usr/local/sbin/tacticallink-deploy. Run ci-setup.sh again after changing this file.
set -euo pipefail

APP=/opt/tacticallink/app
LOCK=/run/lock/tacticallink-deploy.lock

compose() { docker compose --env-file deploy/tactical-link/.env -f deploy/tactical-link/docker-compose.yml "$@" </dev/null; }

is_healthy() {
  for _ in $(seq 30); do
    if compose exec -T tactical-link dotnet TacticalLink.Server.dll --health-check >/dev/null 2>&1; then return 0; fi
    sleep 2
  done
  return 1
}

go_back() {
  # Goes on to the end, also when GitHub has closed the connection.
  set +e
  echo "FAILED. Going back to the previous version."
  docker image tag "$old_image" "$image_name"
  git checkout --quiet --detach "$old_commit"
  compose up -d --no-build
  if is_healthy; then echo "The previous version runs again."; else echo "The previous version is not healthy either. Look at the server."; fi
  exit 1
}

main() {
  local request=${SSH_ORIGINAL_COMMAND:-$*}
  if [[ ! $request =~ ^deploy\ (v[0-9]+\.[0-9]+\.[0-9]+(-rc\.[0-9]+)?)$ ]]; then
    echo "Use: deploy vX.Y.Z or deploy vX.Y.Z-rc.N"
    exit 2
  fi
  local version=${BASH_REMATCH[1]}
  exec 9>"$LOCK"
  flock -n 9 || { echo "Another update is running."; exit 1; }
  cd "$APP"
  if [[ -n $(git status --porcelain --untracked-files=no) ]]; then
    echo "Files on the server have been changed by hand. Nothing was done."
    exit 1
  fi

  git fetch --quiet origin main "refs/tags/$version:refs/tags/$version"
  if ! git merge-base --is-ancestor "$version^{commit}" FETCH_HEAD; then
    echo "$version is not a release from main. Nothing was done."
    exit 1
  fi

  local container
  container=$(compose ps -q tactical-link)
  [[ -n $container ]] || { echo "The server is not running, so there is no version to go back to. Start it by hand first."; exit 1; }
  old_commit=$(git rev-parse HEAD)
  old_image=$(docker inspect -f '{{.Image}}' "$container")
  image_name=$(docker inspect -f '{{.Config.Image}}' "$container")
  # Keeps the image when the new one takes over its name.
  docker image tag "$old_image" "${image_name%%:*}:previous"

  trap '' HUP PIPE
  # Pilots stay connected while it builds.
  { git checkout --quiet --detach "$version" && compose build --quiet tactical-link && compose up -d --no-build && is_healthy; } || go_back
  echo "$version runs ($(git rev-parse --short HEAD)). Before: $(git describe --tags --always "$old_commit")."
}

main "$@"
