#!/usr/bin/env bash
# Opus's conformance material in samples/opus/ (docs/decisions/2026-11-29-opus-decoder.md):
#   - RFC 8251's test vectors (testvectorNN.bit, the bitstreams in opus_demo's framing, and testvectorNN.dec and
#     testvectorNNm.dec, the reference decoder's 48 kHz stereo 16-bit output, with and without CELT's 180-degree phase
#     shift; RFC 8251, 11), checked against the SHA-1 hashes the RFC lists (tools/opus-vectors.sha1).
#   - opus_compare, RFC 6716's own comparison (6, Conformance), compiled from the source in its Appendix A.
# 74 MB to download, so it runs once: nothing is done while both are in place. make-samples.sh calls it.
set -euo pipefail
cd "$(dirname "$0")/.."
dir=samples/opus
mkdir -p "$dir"

if ! (cd "$dir" && sha1sum --quiet -c ../../tools/opus-vectors.sha1) > /dev/null 2>&1; then
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  # opus-codec.org's copy of the tarball the RFC names (www.ietf.org's proceedings); the hashes decide, not the host.
  curl -fsSL --retry 3 -o "$tmp/vectors.tar.gz" https://opus-codec.org/static/testvectors/opus_testvectors-rfc8251.tar.gz \
    || curl -fsSL --retry 3 -o "$tmp/vectors.tar.gz" https://www.ietf.org/proceedings/98/slides/materials-98-codec-opus-newvectors-00.tar.gz
  tar -xzf "$tmp/vectors.tar.gz" -C "$tmp"
  find "$tmp" -name 'testvector*' -exec cp {} "$dir/" \;
  (cd "$dir" && sha1sum --quiet -c ../../tools/opus-vectors.sha1)
fi

if [ ! -x "$dir/opus_compare" ]; then
  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  # Appendix A.1's extraction: the base64 lines of A.3 are a tarball of the reference implementation.
  curl -fsSL --retry 3 -o "$tmp/rfc6716.txt" https://www.rfc-editor.org/rfc/rfc6716.txt
  grep '^\ \ \ ###' "$tmp/rfc6716.txt" | sed -e 's/...###//' | base64 --decode | tar -xzf - -C "$tmp"
  cc -O2 -o "$dir/opus_compare" "$tmp/opus-rfc6716/src/opus_compare.c" -lm
fi
