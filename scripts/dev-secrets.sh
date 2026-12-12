#!/usr/bin/env bash
# Replaces CHANGE_ME placeholders in .env with random, local-only values. Idempotent.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ -f .env ]] || cp .env.example .env
while grep -q '=CHANGE_ME$' .env; do
  key=$(grep -m1 '=CHANGE_ME$' .env | cut -d= -f1)
  val=$(head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40)
  [[ "$key" == "ADMIN_PASSWORD" ]] && val="Adm1n-${val:0:20}"
  sed -i "s|^${key}=CHANGE_ME$|${key}=${val}|" .env
done
chmod 600 .env
echo ".env ready (values are random and local to this machine)"
