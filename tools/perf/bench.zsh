# Settings and functions serve.sh, hist-bench.sh, and starve.sh share. The script sourcing this sets here to
# tools/perf.

dns_port=15353
upstream_port=15399
web_port=15380
admin_password=bench-admin-pass
dnsperf=$here/DnsPerf/bin/Release/net10.0/DnsPerf.dll

if [[ ! -f $dnsperf ]]; then
  print -u2 "$dnsperf not found. Build it first: dotnet build tools/perf/DnsPerf/DnsPerf.csproj -c Release"
  exit 1
fi

# Waits until the server writing the log $1 has started or failed.
wait_ready() {
  until grep -q -E 'started successfully|Failed' $1; do sleep 0.2; done
}

# Writes a loopback config folder at $1, starts the server built in the repo $3 once so it makes its databases,
# logging to $2, stops it, and seeds a month of query history.
seed_folder() {
  local folder=$1 log=$2 repo=$3 pid
  rm -rf $folder
  dotnet $dnsperf config --folder $folder --dns-port $dns_port --upstream-port $upstream_port

  $here/serve.sh $folder $repo > $log 2>&1 &
  pid=$!
  wait_ready $log
  kill -TERM $pid
  wait $pid || true

  sqlite3 $folder/history.db < $here/seed.sql

  # A build with the daily sums made them at its first start, from no rows; fill them from the seeded rows the way
  # its migration would have.
  if [[ -n $(sqlite3 $folder/history.db "SELECT name FROM sqlite_master WHERE name = 'domain_days'") ]]; then
    sqlite3 $folder/history.db "INSERT INTO domain_days (day, name, queries, blocked, last_blocked_id) SELECT at - (at % 86400000), name, count(*), sum(result = 3), max(CASE WHEN result = 3 THEN id END) FROM queries GROUP BY at - (at % 86400000), name;"
    echo "domain_days $(sqlite3 $folder/history.db 'SELECT count(*) FROM domain_days')"
  fi
}
