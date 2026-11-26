#!/bin/zsh
# Usage: serve.sh <config folder> [repo]
#   Runs the Release DnsServerApp built in repo (default: this one) on the folder, with the web UI on
#   127.0.0.1:15380 and the admin password bench.zsh names.
here=${0:A:h}
source $here/bench.zsh
if (( $# < 1 )); then
  print -u2 "Usage: serve.sh <config folder> [repo]"
  exit 2
fi

repo=${${2:-${here:h:h}}:A}
export DNS_SERVER_WEB_SERVICE_LOCAL_ADDRESSES=127.0.0.1
export DNS_SERVER_WEB_SERVICE_HTTP_PORT=$web_port
export DNS_SERVER_ADMIN_PASSWORD=$admin_password
exec dotnet $repo/DnsServerApp/bin/Release/DnsServerApp.dll $1
