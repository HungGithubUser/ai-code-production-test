#!/bin/sh
# Part 3, inside WSL, from this folder's copy on the Linux disk:  sh harness/run-part3.sh <stack> setup | build <label=dir ...> | run <mode> <jobs> <label ...> | cleanup
# run-part2.sh with a stack number: each stack is one PostgreSQL and one runner container with the limits of part 2.
set -e
S=s12-$1; shift
case "$1" in
  setup)
    docker build -q -t s12-runner harness/strict
    docker network create $S-net
    docker run -d --name $S-pg --network $S-net --cpus 0.75 -e POSTGRES_PASSWORD=pw --tmpfs /var/lib/postgresql/data \
      postgres:17-alpine -c max_connections=600 -c fsync=off
    docker run -d --name $S-run --network $S-net --cpus 2.25 --memory 8g --init -u "$(id -u):$(id -g)" \
      -e HOME=/tmp -e PG_HOST=$S-pg -v "$PWD:/repo" s12-runner sleep infinity ;;
  build) shift; for x in "$@"; do docker exec $S-run node harness/build.js "${x#*=}" "${x%%=*}" || true; done ;;
  run) mode=$2; jobs=$3; shift 3
    printf '%s\n' "$@" | xargs -P "$jobs" -I{} docker exec -e SUFFIX="$SUFFIX" $S-run node harness/strict/run-strict.js {} "$mode" ;;
  cleanup) docker rm -f $S-run $S-pg; docker network rm $S-net ;;
esac
