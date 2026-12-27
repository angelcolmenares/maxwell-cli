#!/usr/bin/env bash
# ---
# description: Ask an agent that can see images a question about one or more images or folders of images - how many cats there are, what a photo shows, whether the person in a reference photo appears. Use it whenever you need to know what is in an image and can't see it yourself.
# timeout: 600
# ---
# Usage: vision.sh [--agent NAME] [--together] [--ref FILE]... QUESTION FILE|FOLDER...
#
#   QUESTION     What to ask, in your words: "How many cats are in the image?".
#   FILE|FOLDER  One or more images (png, jpg, jpeg, gif, webp, bmp). A folder means the images
#                directly in it (not its subfolders). Relative paths are from the working directory.
#   --together   Send all the images in one request, for questions that compare them ("which one
#                is sharpest?", "in which of these does the same person appear?"). Without it each
#                image is asked about separately - more reliable for per-image questions, and one
#                failure doesn't stop the rest.
#   --ref FILE   A reference image, sent with every request and labelled as what or who to look
#                for: --ref ignacio.jpg "Does the person in the reference image appear in this
#                photo?" party/. Repeat it for several references. Vision models are not face
#                recognition systems: treat "is X in the photo" answers as a filter, not proof;
#                some models refuse to identify people at all.
#   --agent NAME The agent that sees the images (default ImageAssistant, or MAXWELL_VISION_AGENT).
#                It needs a vision-capable model.
#
# Output: one "### <file>" section per image with its answer (with --together, a single answer).
# Exit code 0 when every image was answered; 1 when some failed (their sections say why); 2 for
# a usage error or when the agent can't run at all. Each image is a separate model call, so for
# more than about 15 images call it in batches to stay within the 10-minute limit.

set -u
shopt -s nullglob nocasematch

usage() {
  echo "vision.sh: $1" >&2
  echo "usage: vision.sh [--agent NAME] [--together] [--ref FILE]... QUESTION FILE|FOLDER..." >&2
  exit 2
}

# On Windows (Git Bash) accept C:\photos\a.jpg as well as C:/photos/a.jpg.
normalize() {
  case "${OSTYPE:-}" in
    msys* | cygwin*) printf '%s' "${1//\\//}" ;;
    *) printf '%s' "$1" ;;
  esac
}

# Progress for the user, shown live under run_library in Maxwell (MAXWELL_PROGRESS=1); not seen by the model.
progress() {
  [ "${MAXWELL_PROGRESS:-}" = 1 ] && printf '::progress%s:: %s\n' "$1" "$2" >&2
  return 0
}

# The first line of an answer, short enough for one progress line.
gist() {
  local first="${1%%$'\n'*}"
  [ ${#first} -gt 90 ] && first="${first:0:87}..."
  printf '%s' "$first"
}

is_image() { [[ "$1" =~ \.(png|jpe?g|gif|webp|bmp)$ ]]; }

agent="${MAXWELL_VISION_AGENT:-ImageAssistant}"
together=0
refs=()

while [ $# -gt 0 ]; do
  case "$1" in
    --agent) [ $# -ge 2 ] || usage "--agent needs a name"; agent="$2"; shift 2 ;;
    --agent=*) agent="${1#*=}"; shift ;;
    --together) together=1; shift ;;
    --ref) [ $# -ge 2 ] || usage "--ref needs an image"; refs+=("$(normalize "$2")"); shift 2 ;;
    --ref=*) refs+=("$(normalize "${1#*=}")"); shift ;;
    --) shift; break ;;
    -h | --help) sed -n 's/^# \{0,1\}//; /^Usage:/,/^Output:/p' "$0" | sed '$d'; exit 0 ;;
    -*) usage "unknown option $1" ;;
    *) break ;;
  esac
done

[ $# -ge 2 ] || usage "give a question and at least one image or folder"
question="$1"
shift

for ref in ${refs[@]+"${refs[@]}"}; do
  [ -f "$ref" ] || usage "reference image not found: $ref"
  is_image "$ref" || usage "reference is not an image (png, jpg, jpeg, gif, webp, bmp): $ref"
done

images=()
problems=()
for arg in "$@"; do
  path="$(normalize "$arg")"
  if [ -d "$path" ]; then
    before=${#images[@]}
    for file in "${path%/}"/*; do
      if [ -f "$file" ] && is_image "$file"; then images+=("$file"); fi
    done
    [ ${#images[@]} -gt "$before" ] || problems+=("$arg: no images directly in this folder")
  elif [ -f "$path" ]; then
    if is_image "$path"; then images+=("$path"); else problems+=("$arg: not an image (png, jpg, jpeg, gif, webp, bmp)"); fi
  else
    problems+=("$arg: not found")
  fi
done

if [ ${#images[@]} -eq 0 ]; then
  printf '%s\n' "${problems[@]}" >&2
  usage "no images to examine"
fi

# The Maxwell that started this library (MAXWELL_CLI), else maxwell-cli on the PATH.
maxwell() {
  local cli
  cli="$(normalize "${MAXWELL_CLI:-maxwell-cli}")"
  case "$cli" in
    *.dll) dotnet "$cli" "$@" ;;
    *) "$cli" "$@" ;;
  esac
}

if [ -z "${MAXWELL_CLI:-}" ] && ! command -v maxwell-cli >/dev/null 2>&1; then
  usage "can't find Maxwell: run this from a Maxwell agent (which sets MAXWELL_CLI) or put maxwell-cli on the PATH"
fi

errors="$(mktemp)"
answer_file="$(mktemp)"
trap 'rm -f "$errors" "$answer_file"' EXIT

preamble="You are answering for another agent that can't see these images, so answer the question directly and concretely, from what you see.

Question: $question
"
references=""
for ref in ${refs[@]+"${refs[@]}"}; do
  references+="Reference image (what or who to look for): @\"$ref\""$'\n'
done

# Runs one request; prints the answer, or why it failed. Returns Maxwell's exit code.
ask() {
  local answer code
  answer="$(maxwell --agent "$agent" -t --prompt "$1" </dev/null 2>"$errors")"
  code=$?
  if [ $code -eq 0 ]; then
    printf '%s\n' "$answer"
  else
    last_error="$(grep -v '^[[:space:]]*\[attach\]' "$errors" | tail -n 5 | tr '\n' ' ')"
    echo "FAILED (exit code $code): $last_error"
  fi
  return $code
}

failed=0

# Lists the arguments that weren't images, and exits: $1, else 1 if anything failed, else 0.
finish() {
  if [ ${#problems[@]} -gt 0 ]; then
    echo
    echo "### Not examined"
    printf -- '- %s\n' "${problems[@]}"
    failed=1
  fi
  exit "${1:-$failed}"
}

last_error=""
previous_error=""
if [ $together -eq 1 ]; then
  prompt="$preamble"$'\n'"$references"
  for image in "${images[@]}"; do
    prompt+="Image to examine: @\"$image\""$'\n'
  done
  echo "### ${#images[@]} images together"
  progress "" "asking $agent about ${#images[@]} images together"
  started=$SECONDS
  ask "$prompt" >"$answer_file" # not in a subshell: ask sets last_error
  code=$?
  cat "$answer_file"
  if [ $code -eq 0 ]; then
    progress "-success" "done ($((SECONDS - started))s): $(gist "$(cat "$answer_file")")"
  else
    progress "-failure" "failed: $(gist "$last_error")"
  fi
  [ $code -eq 2 ] || [ $code -eq 130 ] && finish 2
  [ $code -eq 0 ] || failed=1
else
  total=${#images[@]}
  n=0
  progress "" "asking $agent about $total image$([ $total -eq 1 ] || echo s), one at a time"
  for image in "${images[@]}"; do
    n=$((n + 1))
    echo "### $image"
    started=$SECONDS
    ask "$preamble"$'\n'"$references""Image to examine: @\"$image\"" >"$answer_file" # not in a subshell: ask sets last_error
    code=$?
    cat "$answer_file"
    if [ $code -eq 0 ]; then
      progress "-success" "$n/$total $image ($((SECONDS - started))s): $(gist "$(cat "$answer_file")")"
    else
      progress "-failure" "$n/$total $image: $(gist "$last_error")"
    fi
    if [ $code -ne 0 ]; then
      failed=1
      # Exit code 2 (nested too deep, a usage error) or 130 (cancelled) won't
      # get better on the next image.
      if [ $code -eq 2 ] || [ $code -eq 130 ]; then
        echo "Stopped: the remaining images were not examined."
        finish 2
      fi
      # The same error twice in a row (no such agent, the model's server down): it isn't the image.
      if [ "$last_error" = "$previous_error" ]; then
        echo "Stopped after the same error twice: the remaining images were not examined."
        finish 1
      fi
      previous_error="$last_error"
    else
      previous_error=""
    fi
    echo
  done
fi

finish
