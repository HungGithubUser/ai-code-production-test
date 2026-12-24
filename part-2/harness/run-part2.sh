#!/bin/sh
# Part 2, inside WSL, from this folder's copy on the Linux disk:  sh harness/run-part2.sh setup | build <label=dir ...> | run <mode> <jobs> <label ...> | cleanup
# One PostgreSQL and one runner container, together at most 3 CPUs. Several versions share the runner.
set -e
case "$1" in
  setup)
    docker build -q -t s11-runner harness/strict
    docker network create s11-net
    docker run -d --name s11-pg --network s11-net --cpus 0.75 -e POSTGRES_PASSWORD=pw --tmpfs /var/lib/postgresql/data \
      postgres:17-alpine -c max_connections=600 -c fsync=off
    docker run -d --name s11-run --network s11-net --cpus 2.25 --memory 8g --init -u "$(id -u):$(id -g)" \
      -e HOME=/tmp -e PG_HOST=s11-pg -v "$PWD:/repo" s11-runner sleep infinity ;;
  build) shift; for x in "$@"; do docker exec s11-run node harness/build.js "${x#*=}" "${x%%=*}" || true; done ;;
  run) mode=$2; jobs=$3; shift 3
    printf '%s\n' "$@" | xargs -P "$jobs" -I{} docker exec -e SUFFIX="$SUFFIX" s11-run node harness/strict/run-strict.js {} "$mode" ;;
  cleanup) docker rm -f s11-run s11-pg; docker network rm s11-net; docker rmi s11-runner ;;
esac
