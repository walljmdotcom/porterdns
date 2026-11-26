#!/bin/zsh
# Usage: hist-bench.sh <label> <out dir> [repo]
#   Seeds a month of query history into a fresh config folder under <out dir>, starts the server built in repo
#   (default: this one) on it, and times each history API call the Queries page and Overview make. Writes
#   <out dir>/api-<label>.txt.
set -e
zmodload zsh/datetime
here=${0:A:h}
source $here/bench.zsh
if (( $# < 2 )); then
  print -u2 "Usage: hist-bench.sh <label> <out dir> [repo]"
  exit 2
fi

label=$1
out=${2:A}
repo=${${3:-${here:h:h}}:A}
mkdir -p $out
folder=$out/hist-folder
log=$out/serve-$label.log
result=$out/api-$label.txt

seed_folder $folder $log $repo

start=$EPOCHREALTIME
$here/serve.sh $folder $repo > $log 2>&1 &
pid=$!
trap 'kill -TERM $pid 2> /dev/null' EXIT
wait_ready $log
echo "startup_s $(( EPOCHREALTIME - start ))" > $result
$here/api-times.sh $web_port $admin_password >> $result
kill -TERM $pid
wait $pid || true
cat $result
