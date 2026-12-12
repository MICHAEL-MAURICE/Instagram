#!/usr/bin/env bash
# Reproducible benchmark suite. Requires the compose stack running (docker compose up -d) and a seed:
#   benchmarks/run-benchmarks.sh seed
#   benchmarks/run-benchmarks.sh ramp|strategies|visibility|ranking|cold|spike|uploads|mixed|fanout|soak|all
# Every run writes a JSON file (environment, config, histograms, timeline, container CPU) to
# benchmarks/Results/<date>/. All load is generated on the same host as the system under test.
set -euo pipefail
cd "$(dirname "$0")/.."
LG=(dotnet run --project benchmarks/Instagram.LoadGenerator -c Release --no-build --)
dotnet build benchmarks/Instagram.LoadGenerator -c Release -v quiet -nologo >/dev/null
D=${DURATION:-30}

cfg() { "${LG[@]}" config "$@" >/dev/null; sleep 3; }   # runtime feed config (2 s cache per instance)
reset() { cfg --strategy Hybrid --visibility Strict --ranking true; }

case "${1:-all}" in
  seed)
    "${LG[@]}" seed --users "${USERS:-10000}" --follows "${FOLLOWS:-50}" --celebrities 3 --celebrity-followers "${CELEB_FOLLOWERS:-50000}" --posts 2 --celebrity-posts 10 ;;
  ramp)
    reset
    "${LG[@]}" ramp --scenario feed --rates "${RATES:-100,250,500,750,1000,5000,10000}" --step "$D" --warmup 15 --slo-p99 "${SLO:-500}" --stop-on-violation false --label ramp-feed ;;
  strategies)
    for s in Push Pull Hybrid; do cfg --strategy "$s"; "${LG[@]}" run --scenario feed --rate "${RATE:-400}" --duration "$D" --warmup 15 --label "strategy-$s-${RATE:-400}rps"; done; reset ;;
  visibility)
    for v in Strict Cached; do cfg --visibility "$v"; "${LG[@]}" run --scenario feed --rate "${RATE:-500}" --duration "$D" --warmup 15 --label "visibility-$v-${RATE:-500}rps"; done
    cfg --visibility Cached; "${LG[@]}" ramp --scenario feed --rates 500,750,1000,1250 --step "$D" --warmup 15 --slo-p99 "${SLO:-500}" --stop-on-violation false --label ramp-feed-cached; reset ;;
  ranking)
    for r in true false; do cfg --ranking "$r"; "${LG[@]}" run --scenario feed --rate "${RATE:-500}" --duration "$D" --warmup 15 --label "ranking-$r-${RATE:-500}rps"; done; reset ;;
  cold)
    reset
    "${LG[@]}" run --scenario feed --rate "${RATE:-300}" --duration 60 --cold --label "cold-cache-${RATE:-300}rps"
    "${LG[@]}" run --scenario feed --rate "${RATE:-300}" --duration 60 --warmup 20 --label "warm-cache-${RATE:-300}rps" ;;
  spike)
    reset
    "${LG[@]}" run --scenario feed --rate 200 --duration 90 --spike 1500,30,15 --warmup 10 --label spike-200-1500-200 ;;
  uploads)
    # 4000x4000 random-luma JPEG (~11.6 MB, 12 chunks of 1 MiB): noise defeats JPEG compression so the file spans many chunks.
    ffmpeg -loglevel error -y -f lavfi -i "nullsrc=s=4000x4000,geq=lum='random(1)*255':cb=128:cr=128" -frames:v 1 -q:v 1 benchmarks/Scenarios/large.jpg
    for p in 1 4 8; do "${LG[@]}" run --scenario upload --upload-file benchmarks/Scenarios/large.jpg --parallel-chunks "$p" --rate "${UPLOAD_RATE:-1}" --duration "$D" --no-warmup --label "upload-11mb-parallel$p"; done ;;
  mixed)
    reset
    "${LG[@]}" run --scenario mixed --rate "${RATE:-400}" --duration "$D" --warmup 15 --label "mixed-${RATE:-400}rps" ;;
  fanout)
    "${LG[@]}" fanout --strategies Push,Pull,Hybrid --label fanout-comparison ;;
  soak)
    reset
    "${LG[@]}" run --scenario feed --rate "${RATE:-300}" --duration "${SOAK_SECONDS:-600}" --warmup 15 --label "soak-${RATE:-300}rps-${SOAK_SECONDS:-600}s" ;;
  all)
    for s in ramp strategies visibility ranking cold spike mixed fanout uploads; do "$0" "$s"; done ;;
  *) echo "unknown suite $1"; exit 2 ;;
esac
