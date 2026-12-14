# Spaces test vectors

## STAR interop fixtures

`valid-star-fixtures.json` and `invalid-star-fixtures.json` are copied unchanged from
`packages/star/tests/interop/` of [bluesky-social/atproto](https://github.com/bluesky-social/atproto)
at commit `6cac99b3028ae08a73b13b11400405d24a631c89`, which copied them unchanged from
[microcosm.blue/star](https://tangled.org/microcosm.blue/star/tree/main/interop) at commit
`41bdec1fd1be7f6f30a1f961a01442b2fa2ec3c1`, under its MIT / Apache-2.0 license. `StarArchiveTests`
runs every one of them. To update them, copy the files over from a newer upstream commit and change
the commits above; do not edit them here.

## Reference implementation vectors

`space-vectors.json` holds what the reference implementation makes of fixed keys and records: a space
credential's request signature, a KEM shared secret, the MACs of a commit and a record, two serialized
repos, a set hash, and the canonical form of a list of structured field dictionaries. `SpaceVectorTests`
reads it.

`gen-space-vectors.mjs` regenerates it: install
[`@atproto/space`](https://www.npmjs.com/package/@atproto/space) 0.1.1, `@atproto/crypto` 0.5.9,
`@atproto/lex-cbor` 0.1.12, `@atproto/lex-json` 0.2.0 and `structured-headers` 1.0.1, then run
`node gen-space-vectors.mjs > space-vectors.json`. The output is deterministic (fixed keys, RFC 6979
signatures).
