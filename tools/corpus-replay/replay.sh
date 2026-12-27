#!/usr/bin/env bash
# Replay the Bash calls of recorded agent sessions against ps-bash, in three layers (README.md here).
# usage: replay.sh <transcripts folder | extracted set> <work folder> [--model NAME]... [--commands-only NAME]... [--layers read,compact,live]
# The work folder gets the recorded text: keep it outside the repository and delete it when done.
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
root=$(cd "$here/../.." && pwd -P)
[ $# -ge 2 ] || { sed -n '2,4p' "${BASH_SOURCE[0]}" >&2; exit 2; }
from=$1 work=$2; shift 2
layers=read,compact,live choose=()
while [ $# -gt 0 ]; do
    case $1 in
        --model|--commands-only) choose+=("$1" "$2"); shift 2 ;;
        --layers) layers=$2; shift 2 ;;
        *) echo "replay.sh: unknown argument $1" >&2; exit 2 ;;
    esac
done
umask 077
work=$(realpath -m -- "$work")
case $work/ in "$root"/*) echo "replay.sh: the work folder must be outside the repository" >&2; exit 2 ;; esac
mkdir -p "$work"; chmod 700 "$work"

if [ -f "$from/events.jsonl.gz" ]; then set_folder=$from
else
    set_folder=$work/set
    python3 -I "$here/extract.py" "$from" "$set_folder" "${choose[@]}" > "$work/extract.txt"
fi

cores=${FLEET_RUN_CORES:-4}
dotnet build "$here/CorpusReplay.csproj" -c Release -m:"$cores" -v q -nologo
tool() { dotnet "$here/bin/Release/net10.0/corpus-replay.dll" "$@"; }

case ,$layers, in *,read,*) tool read "$set_folder" "$work"; echo "layer 1: $work/read.txt" ;; esac
case ,$layers, in *,compact,*) tool compact "$set_folder" "$work"; echo "layer 2: $work/compact.txt" ;; esac
case ,$layers, in *,live,*)
    # A fixed revision, so that the same calls give the same cases whatever is being tested.
    repo=$work/repo
    rm -rf -- "$work/repo" "$work/bin"
    git clone -q --no-hardlinks "$root" "$repo"
    git -C "$repo" checkout -q -B main "${CORPUS_REPO_REV:-HEAD}"
    git -C "$repo" remote remove origin
    tool pick "$set_folder" "$work" "$repo"
    dotnet publish "$root/src/PsBash.Host" -c Release -r linux-x64 --self-contained true -o "$work/bin" -m:"$cores" -v q -nologo
    dotnet publish "$root/src/PsBash.Shell" -c Release -r linux-x64 --self-contained true -p:PublishAot=true -o "$work/launcher" -m:"$cores" -v q -nologo
    cp "$work/launcher/ps-bash" "$work/bin/ps-bash"
    chmod -R a+rX "$work/bin" "$repo"
    python3 -I "$here/live.py" "$work/cases.jsonl" "$work" --bin "$work/bin" --repo "$repo"
    echo "layer 3: $work/pick.txt $work/live.txt" ;;
esac
