#!/bin/zsh
# Usage: starve.sh <label> <out dir> <cores> [repo]
#   On a seeded month, DNS latency at 200 queries a second (90% cache hits) for 30 s alone, then for 30 s while 8
#   curl loops hit the slow history routes, with the server built in repo (default: this one) and its thread pool
#   sized for <cores> cores. Writes <out dir>/starve-<label>.txt, and the calls each loop finished to
#   <out dir>/starve-calls-<label>.txt.
set -e
here=${0:A:h}
source $here/bench.zsh
if (( $# < 3 )); then
  print -u2 "Usage: starve.sh <label> <out dir> <cores> [repo]"
  exit 2
fi

label=$1
out=${2:A}
cores=$3
repo=${${4:-${here:h:h}}:A}
mkdir -p $out
folder=$out/starve-folder
log=$out/starve-serve-$label.log
result=$out/starve-$label.txt
calls=$out/starve-calls-$label.txt
stop=$out/starve-stop
jar=$out/starve-cookies
rm -f $stop $calls

seed_folder $folder $log $repo

dotnet $dnsperf upstream --port $upstream_port > $out/starve-upstream.log 2>&1 &
up=$!
DOTNET_PROCESSOR_COUNT=$cores $here/serve.sh $folder $repo > $log 2>&1 &
pid=$!
trap 'touch $stop; kill -TERM $pid $up 2> /dev/null' EXIT
wait_ready $log

base=http://127.0.0.1:$web_port/api/v1
curl -s -c $jar -H "Origin: http://127.0.0.1:$web_port" -H 'Content-Type: application/json' \
  -d "{\"username\":\"admin\",\"password\":\"$admin_password\"}" $base/auth/local > /dev/null
now=$(date -u +%Y-%m-%dT%H:%M:%SZ)
d30=$(date -u -v-30d +%Y-%m-%dT%H:%M:%SZ)
y1=$(date -u -v-365d +%Y-%m-%dT%H:%M:%SZ)
urls=(
  "$base/queries/counts"
  "$base/queries/counts?type=HTTPS"
  "$base/stats/top?kind=domains&limit=10&from=$d30&to=$now"
  "$base/stats?bucket=1d&from=$y1&to=$now"
)

echo "== $label, $cores cores, DNS alone" > $result
dotnet $dnsperf load --server 127.0.0.1:$dns_port --qps 200 --duration 30 --hit-ratio 0.9 >> $result 2>&1

hammers=()
for i in 1 2; do
  for u in $urls; do
    ( n=0; while [[ ! -f $stop ]]; do curl -s -b $jar -o /dev/null $u; n=$((n+1)); done; echo "$u $n" >> $calls ) &
    hammers+=($!)
  done
done
sleep 3
echo "== $label, $cores cores, DNS with 8 API loops" >> $result
dotnet $dnsperf load --server 127.0.0.1:$dns_port --qps 200 --duration 30 --hit-ratio 0.9 >> $result 2>&1
touch $stop
for h in $hammers; do wait $h || true; done

kill -TERM $pid
wait $pid || true
kill -TERM $up
wait $up || true
cat $result
