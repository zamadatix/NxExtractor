#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet publish macos/NxExtractor.Mac.csproj -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -o dist/linux
