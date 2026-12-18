#!/usr/bin/env bash
set -euo pipefail

tool_dir=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$tool_dir/../.." && pwd)
output=$(mktemp -d "${TMPDIR:-/tmp}/companion-ocr-benchmark.XXXXXX")
network="companion-ocr-benchmark-${output##*.}"
container="$network-paddle"
paddle_image=companion-paddle-shadow:benchmark
benchmark_image=companion-ocr-benchmark:local

cleanup() {
    docker logs "$container" > "$output/paddle.log" 2>&1 || true
    docker rm -f "$container" >/dev/null 2>&1 || true
    docker network rm "$network" >/dev/null 2>&1 || true
}
trap cleanup EXIT

printf 'Benchmark workspace %s\n' "$output"
dotnet publish "$tool_dir/Companion.OcrBenchmark.csproj" -c Release -o "$output/app"
docker build -t "$paddle_image" "$root/Services/Companion.PaddleOcr"
docker build -t "$benchmark_image" "$tool_dir"
docker network create --internal "$network" >/dev/null
docker run -d --init --name "$container" --network "$network" --network-alias paddle \
    --cpus 1 --memory 1536m "$paddle_image" >/dev/null

mkdir "$output/corpus"
docker run --rm --network "$network" --cpus 1 --memory 1536m \
    --mount "type=bind,src=$tool_dir/generate_corpus.py,dst=/generate.py,readonly" \
    --mount "type=bind,src=$output/app,dst=/app,readonly" \
    --mount "type=bind,src=$output/corpus,dst=/corpus" \
    "$benchmark_image" sh -ec '
        python3 /generate.py /corpus
        dotnet /app/Companion.OcrBenchmark.dll /corpus/labels.json http://paddle:8080 /corpus/report.json
        tesseract --version | head -1
        uname -m
    '
printf 'Report written to %s/corpus/report.json\n' "$output"
