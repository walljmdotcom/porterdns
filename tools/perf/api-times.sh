#!/bin/zsh
# Usage: api-times.sh <web port> <admin password>
port=$1
pass=$2
base="http://127.0.0.1:$port/api/v1"
jar=$(mktemp)
curl -s -c $jar -H "Origin: http://127.0.0.1:$port" -H 'Content-Type: application/json' \
  -d "{\"username\":\"admin\",\"password\":\"$pass\"}" "$base/auth/local" > /dev/null
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
d1=$(date -u -v-1d +%Y-%m-%dT%H:%M:%SZ)
d7=$(date -u -v-7d +%Y-%m-%dT%H:%M:%SZ)
d30=$(date -u -v-30d +%Y-%m-%dT%H:%M:%SZ)
y1=$(date -u -v-365d +%Y-%m-%dT%H:%M:%SZ)
midnight=$(date -u +%Y-%m-%dT00:00:00Z)
calls=(
  "queries page 1|/queries?limit=50"
  "queries counts, no filter|/queries/counts"
  "queries blocked|/queries?limit=50&result=blocked"
  "queries counts blocked|/queries/counts?result=blocked"
  "queries rare rcode|/queries?limit=50&rcode=serverFailure"
  "queries HTTPS type|/queries?limit=50&type=HTTPS"
  "queries domain|/queries?limit=50&domain=d7.com"
  "queries counts domain|/queries/counts?domain=d7.com"
  "queries device|/queries?limit=50&device=dev05"
  "queries counts device|/queries/counts?device=dev05"
  "queries last day|/queries?limit=50&from=$d1&to=$now"
  "queries counts last day|/queries/counts?from=$d1&to=$now"
  "domain seen today|/stats/domains/h3.d3.com?from=$midnight"
  "overview 24h chart|/stats?bucket=15m&from=$d1&to=$now"
  "overview 24h top blocked|/stats/top?kind=blockedDomains&limit=10&from=$d1&to=$now"
  "overview 24h top devices|/stats/top?kind=devices&limit=10&from=$d1&to=$now"
  "overview 7d chart|/stats?bucket=1h&from=$d7&to=$now"
  "overview 7d top blocked|/stats/top?kind=blockedDomains&limit=10&from=$d7&to=$now"
  "overview 30d chart|/stats?bucket=1d&from=$d30&to=$now"
  "overview 30d top blocked|/stats/top?kind=blockedDomains&limit=10&from=$d30&to=$now"
  "overview 30d top domains|/stats/top?kind=domains&limit=10&from=$d30&to=$now"
  "overview 30d top devices|/stats/top?kind=devices&limit=10&from=$d30&to=$now"
  "overview 1y chart|/stats?bucket=1d&from=$y1&to=$now"
  "overview 1y top blocked|/stats/top?kind=blockedDomains&limit=10&from=$y1&to=$now"
  "export last day|/queries/export?from=$d1&to=$now"
)
printf '%-28s %6s %9s %9s %10s\n' call status first_ms median_ms bytes
for entry in $calls; do
  label=${entry%%|*}
  route=${entry#*|}
  times=()
  for i in 1 2 3 4 5 6; do
    out=$(curl -s -b $jar -o /dev/null -w '%{http_code} %{time_total} %{size_download}' "$base$route")
    times+=(${${(s: :)out}[2]})
    code=${${(s: :)out}[1]}
    size=${${(s: :)out}[3]}
  done
  first=$(( ${times[1]} * 1000 ))
  median=$(( $(printf '%s\n' ${times[2,6]} | sort -g | sed -n 3p) * 1000 ))
  printf '%-28s %6s %9.1f %9.1f %10s\n' "$label" $code $first $median $size
done
rm -f $jar
