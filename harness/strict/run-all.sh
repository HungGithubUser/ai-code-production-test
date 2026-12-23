#!/bin/sh
# Round 3, run from the repository root on Linux (or inside WSL) with Docker:
#   sh harness/strict/run-all.sh setup | build | run <mode> [label ...] | cleanup
# Every container is named addf-strict-*. At most JOBS (default 5) versions run at once.
set -e
N=addf-strict
IMG=$N-runner
VERSIONS="A-1 A-2 A-3 A-4 A-5 A-6 B-1 B-2 B-3 B-4 B-5 B-6 C-1 C-2 C-3 C-4 C-5 C-6 D-1 D-2 D-3 D-4 D-5 D-6 E-1 E-2 E-3 E-4 E-5 E-6"
case "$1" in
  setup)
    docker build -q -t $IMG harness/strict
    docker network create $N-net
    docker run -d --name $N-pg --network $N-net -e POSTGRES_PASSWORD=pw --tmpfs /var/lib/postgresql/data \
      postgres:17-alpine -c max_connections=600 -c fsync=off ;;
  build)
    docker run --rm --name $N-build -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$PWD:/repo" $IMG sh -c "
      node harness/build.js reference/correct ref-correct; node harness/build.js reference/naive ref-naive
      for v in $VERSIONS; do node harness/build.js generated/\$v \$v; done" ;;
  run)
    mode=$2; shift 2
    printf '%s\n' ${*:-$VERSIONS} | xargs -P "${JOBS:-5}" -I{} docker run --rm --name $N-$mode-{} --network $N-net \
      -u "$(id -u):$(id -g)" -e HOME=/tmp -e SUFFIX="$SUFFIX" --cpus 3 --memory 3g -v "$PWD:/repo" $IMG \
      node harness/strict/run-strict.js {} $mode ;;
  cleanup)
    docker ps -aq --filter "name=^$N-" | xargs -r docker rm -f; docker network rm $N-net; docker rmi $IMG ;;
esac
