#!/bin/sh
# Один файл движения для сервера и клиента.
#
#   sh tools/sync-shared.sh            проверить (по умолчанию), упасть при расхождении
#   sh tools/sync-shared.sh --write    скопировать shared/ -> client/Assets/Scripts/Shared/
#
# Правки делаются только в shared/MoveSim.cs. Сервер берёт файл напрямую через
# <Compile Include="..\shared\MoveSim.cs" />, клиент — побайтовой копией,
# которую Unity компилирует вместе с Assembly-CSharp.
# POSIX sh: /storage смонтирован noexec, поэтому вызывать через `sh`, а не ./.
set -eu

ROOT=$(cd "$(dirname "$0")/.." && pwd)
SRC="$ROOT/shared/MoveSim.cs"
DST="$ROOT/client/Assets/Scripts/Shared/MoveSim.cs"
MODE=${1:---check}

if [ ! -f "$SRC" ]; then
    echo "sync-shared: нет $SRC" >&2
    exit 1
fi

sha() { sha256sum "$1" | cut -d' ' -f1; }

if [ "$MODE" = "--write" ]; then
    mkdir -p "$(dirname "$DST")"
    cp "$SRC" "$DST"
    echo "sync-shared: copied $(sha "$SRC") MoveSim.cs -> client/Assets/Scripts/Shared/"
    exit 0
fi

if [ "$MODE" != "--check" ]; then
    echo "usage: sh tools/sync-shared.sh [--check|--write]" >&2
    exit 2
fi

if [ ! -f "$DST" ]; then
    echo "sync-shared: клиентской копии нет ($DST)" >&2
    echo "             выполните: sh tools/sync-shared.sh --write" >&2
    exit 1
fi

S=$(sha "$SRC")
D=$(sha "$DST")
if [ "$S" != "$D" ]; then
    echo "sync-shared: РАСХОЖДЕНИЕ MoveSim.cs" >&2
    echo "  shared:  $S" >&2
    echo "  client:  $D" >&2
    echo "  правьте shared/MoveSim.cs и выполните sh tools/sync-shared.sh --write" >&2
    exit 1
fi

echo "sync-shared: ok $S"
