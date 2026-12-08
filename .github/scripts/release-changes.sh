#!/usr/bin/env bash
# Copyright (C) 2026 SharpEmu Emulator Project
# SPDX-License-Identifier: GPL-2.0-or-later

set -euo pipefail

if [ "$#" -ne 4 ]; then
  echo "usage: $0 <owner/repo> <base ref, may be empty> <head ref> <max lines>" >&2
  exit 2
fi

repo="$1"
base="$2"
head="$3"
max="$4"
repo_url="${GITHUB_SERVER_URL:-https://github.com}/${repo}"

line='select((.parents | length) < 2)
  | [.sha, (if .author.login then "@" + .author.login else .commit.author.name end), (.commit.message | split("\n")[0])]
  | @tsv'

credit() {
  local sha="$1" author="$2" name
  local -a names=("${author}")
  while IFS= read -r name; do
    if [ -n "${name}" ] && [[ ! " ${names[*]} " == *" ${name} "* ]]; then
      names+=("${name}")
    fi
  done < <(git log -1 --format='%(trailers:key=Co-authored-by,valueonly,separator=%x0a)' "${sha}" 2>/dev/null |
    sed -nE 's/.*<([0-9]+[+])?([A-Za-z0-9-]+)@users[.]noreply[.]github[.]com>.*/@\2/Ip')
  local IFS=,
  printf '%s' "${names[*]}" | sed 's/,/, /g'
}

changes="$(mktemp)"
trap 'rm -f "${changes}"' EXIT

if [ -n "${base}" ]; then
  gh api --paginate "repos/${repo}/compare/${base}...${head}?per_page=100" --jq ".commits[] | ${line}" > "${changes}"
else
  gh api "repos/${repo}/commits/${head}" --jq "${line}" > "${changes}"
fi

total="$(wc -l < "${changes}")"
head -n "${max}" "${changes}" | while IFS=$'\t' read -r sha author subject; do
  printf -- '- %s ([`%s`](%s/commit/%s)) by %s\n' "${subject}" "${sha:0:7}" "${repo_url}" "${sha}" "$(credit "${sha}" "${author}")"
done

if [ "${total}" -gt "${max}" ]; then
  printf '\n_…and %s more commits: %s/compare/%s...%s_\n' "$((total - max))" "${repo_url}" "${base}" "${head}"
fi
