#!/usr/bin/env bash
# Tests a deployed LedgerStack. Checks that unsigned requests are refused, then uses
# SigV4-signed requests to create an account, post a charge, replay it, and read the balance.
#
# Usage: verify-deployment.sh <api-url>
# Needs AWS_REGION and credentials allowed to call the API (AWS_ACCESS_KEY_ID,
# AWS_SECRET_ACCESS_KEY, and AWS_SESSION_TOKEN for temporary credentials) in the environment.
set -euo pipefail

api="${1:?usage: verify-deployment.sh <api-url>}"
api="${api%/}"
region="${AWS_REGION:?AWS_REGION is not set}"
: "${AWS_ACCESS_KEY_ID:?AWS credentials are not set}" "${AWS_SECRET_ACCESS_KEY:?AWS credentials are not set}"

response="$(mktemp)"
trap 'rm -f "$response"' EXIT

# Credentials go to curl through a config on stdin, so they never appear in the process list.
credentials_config() {
  printf 'user = "%s:%s"\n' "$AWS_ACCESS_KEY_ID" "$AWS_SECRET_ACCESS_KEY"
  if [[ -n "${AWS_SESSION_TOKEN:-}" ]]; then
    printf 'header = "x-amz-security-token: %s"\n' "$AWS_SESSION_TOKEN"
  fi
}

# request METHOD PATH EXPECTED_STATUS [BODY] [HEADER...]
# Sends a signed request and fails the script unless it returns EXPECTED_STATUS. The response
# body is left in $response. GETs are retried on transient errors (e.g., a Lambda cold start).
request() {
  local method=$1 path=$2 expected=$3 body=${4:-}
  local args=(--silent --show-error --max-time 30 --output "$response" --write-out '%{http_code}'
    --request "$method" --aws-sigv4 "aws:amz:${region}:execute-api" --config -)
  if [[ "$method" == GET ]]; then
    args+=(--retry 3 --retry-delay 5)
  fi
  if [[ -n "$body" ]]; then
    args+=(--header 'Content-Type: application/json' --data "$body")
  fi
  local header
  for header in "${@:5}"; do
    args+=(--header "$header")
  done

  local status
  status=$(credentials_config | curl "${args[@]}" "${api}${path}")
  check "$method $path" "$status" "$expected"
}

check() {
  local what=$1 status=$2 expected=$3
  if [[ "$status" != "$expected" ]]; then
    echo "::error::${what} returned ${status}, expected ${expected}: $(head -c 500 "$response")"
    exit 1
  fi
  echo "${what} -> ${status}"
}

# The API must not be reachable without a signature.
status=$(curl --silent --max-time 30 --output "$response" --write-out '%{http_code}' "${api}/accounts")
check "unsigned GET /accounts" "$status" 403

request GET / 200
request GET '/accounts?limit=1' 200

request POST /accounts 201 '{"name":"Deploy check","currency":"CAD"}'
account=$(jq -r '.id' "$response")

key="deploy-check-$(date +%s)-$RANDOM"
charge='{"type":"Charge","amount":1000,"currency":"CAD"}'
request POST "/accounts/${account}/transactions" 201 "$charge" "Idempotency-Key: ${key}"
transaction=$(jq -r '.id' "$response")

# Retrying with the same key replays the original transaction.
request POST "/accounts/${account}/transactions" 200 "$charge" "Idempotency-Key: ${key}"
if [[ "$(jq -r '.id' "$response")" != "$transaction" ]]; then
  echo "::error::The replay returned a different transaction."
  exit 1
fi

request GET "/accounts/${account}/balance" 200
if [[ "$(jq -r '.balance' "$response")" != 1000 ]]; then
  echo "::error::Expected a balance of 1000: $(cat "$response")"
  exit 1
fi

# Keys longer than 255 characters are rejected.
request POST "/accounts/${account}/transactions" 400 "$charge" "Idempotency-Key: $(printf 'k%.0s' {1..256})"

echo "Deployment verified."
