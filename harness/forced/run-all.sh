#!/bin/sh
# The two forced cases, run from the repository root on Linux (or inside WSL) with Docker:
#   sh harness/forced/run-all.sh setup | build [label ...] | run <keeps-asking|service-off> [label ...] | cleanup
# Every container is named aicode-forced-*. At most JOBS (default 4) versions run at once.
# Without labels: the 16 versions that did not charge twice in test (f).
set -e
N=aicode-forced
IMG=$N-runner
VERSIONS="A-1 A-2 B-2 B-3 C-1 D-1 D-2 D-3 D-4 D-5 D-6 E-1 E-2 E-3 E-5 E-6"
case "$1" in
  setup)
    docker build -q -t $IMG harness/strict
    docker network create $N-net
    docker run -d --name $N-pg --network $N-net --cpus 0.8 -e POSTGRES_PASSWORD=pw --tmpfs /var/lib/postgresql/data \
      postgres:17-alpine -c max_connections=600 -c fsync=off ;;
  build)
    shift
    docker run --rm --name $N-build --cpus 3 -u "$(id -u):$(id -g)" -e HOME=/tmp -v "$PWD:/repo" $IMG sh -c "
      for v in ${*:-$VERSIONS}; do node harness/build.js generated/\$v \$v; done" ;;
  run)
    testcase=$2; shift 2
    printf '%s\n' ${*:-$VERSIONS} | xargs -P "${JOBS:-4}" -I{} docker run --rm --name $N-$testcase-{} --network $N-net \
      -u "$(id -u):$(id -g)" -e HOME=/tmp -e SUFFIX="$SUFFIX" --cpus 0.4 --memory 1500m -v "$PWD:/repo" $IMG \
      node harness/forced/run-forced.js {} $testcase ;;
  cleanup)
    docker ps -aq --filter "name=^$N-" | xargs -r docker rm -f; docker network rm $N-net; docker rmi $IMG ;;
  *)
    echo "usage: see the top of this file"; exit 2 ;;
esac
