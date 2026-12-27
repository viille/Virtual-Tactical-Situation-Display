#!/usr/bin/env bash
# Run once as root on the TacticalLink server. Lets GitHub Actions update the server, and nothing else.
# Running it again installs the newest ci-deploy.sh and replaces the key.
set -euo pipefail

APP=/opt/tacticallink/app
COMMAND=/usr/local/sbin/tacticallink-deploy
HOST=link.vtsd.app
NAME=vtsd-github-deploy

cd "$APP"
git fetch --quiet origin main
new_command=$(mktemp)
folder=$(mktemp -d)
trap 'rm -rf "$folder" "$new_command"' EXIT
git show origin/main:deploy/tactical-link/ci-deploy.sh > "$new_command"
bash -n "$new_command"
install -m 755 "$new_command" "$COMMAND"

ssh-keygen -q -t ed25519 -N '' -C "$NAME" -f "$folder/key"
keys="$HOME/.ssh/authorized_keys"
install -d -m 700 "$HOME/.ssh"
touch "$keys"
chmod 600 "$keys"
cp -p "$keys" "$keys.before-$NAME"
# All other keys stay. awk also ends the last line if it has no line break.
awk -v name="$NAME" '$NF != name' "$keys.before-$NAME" > "$folder/keys"
echo "restrict,command=\"$COMMAND\" $(cat "$folder/key.pub")" >> "$folder/keys"
cat "$folder/keys" > "$keys"

cat <<TEXT

Done. Now open this page:
https://github.com/viille/Virtual-Tactical-Situation-Display/settings/environments
Create the environment "tacticallink-server" and add these two secrets.
Do not send the first one to anyone. It is not saved on this server.

=== TACTICAL_LINK_DEPLOY_KEY (with the BEGIN and END lines) ===
$(cat "$folder/key")

=== TACTICAL_LINK_KNOWN_HOSTS (one line) ===
$HOST $(cut -d' ' -f1,2 /etc/ssh/ssh_host_ed25519_key.pub)
TEXT
