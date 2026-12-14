// Regenerates space-vectors.json with the reference implementation. See README.md.
import { createHash } from 'node:crypto'
import { P256Keypair } from '@atproto/crypto'
import { cidForLex } from '@atproto/lex-cbor'
import { lexToJson } from '@atproto/lex-json'
import * as space from '@atproto/space'
import { parseDictionary, serializeDictionary } from 'structured-headers'

const b64 = (bytes) => Buffer.from(bytes).toString('base64')
const sha256 = (text) => createHash('sha256').update(text).digest()

// Fixed keys; signatures are RFC 6979, so the output is the same on every run.
const holder = await P256Keypair.import(sha256('atproto.net space vector key 1'))
const author = await P256Keypair.import(sha256('atproto.net space vector key 2'), { exportable: true })
const ephemeral = await P256Keypair.import(sha256('atproto.net space vector key 3'))

const SPACE = 'at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default'
const REPO = 'did:plc:z72i7hdynmk6r22z27h6tvur'
const REV = '3mwcj3b6uak2f'

const authorization = 'Atproto-Space-Credential eyJhbGciOiJFUzI1NiJ9.e30.c2ln'
const { headers: signature } = await space.createSpaceSigHeaders({ authorization, audience: REPO, keypair: holder })

const values = [
  ['com.atmoboards.reply', '3mwcj3b6uak2b', { $type: 'com.atmoboards.reply', text: 'añb 😀', n: -5, big: 2 ** 40, ok: true, none: null }],
  ['com.atmoboards.thread', 'A', { $type: 'com.atmoboards.thread', list: [1, 'a', { b: false }], bytes: new Uint8Array([1, 2]) }],
  ['com.atmoboards.thread', 'a', { $type: 'com.atmoboards.thread', bb: 1, a: 2, ref: await cidForLex({ text: 'x' }) }],
  ['com.atmoboards.thread', 'a-b', {}],
  ['com.atmoboards.thread', 'a:b', { text: 'x'.repeat(300) }],
  ['com.atmoboards.threads', 'a', { text: '' }],
]
const records = await Promise.all(values.map(([c, r, v]) => space.serializeRecord(c, r, v)))

async function repo(records) {
  const commit = space.RepoCommit.fromRecords(records).toCommit({ space: SPACE, repo: REPO, rev: REV })
  const chunks = []
  for await (const chunk of space.writeRepoStar(commit, records)) chunks.push(chunk)
  const sharedSecret = space.decapsulate(author, ephemeral.did())
  const request = space.parseMacRequest(space.formatMacRequest('atproto-space-commit', ephemeral.did()), 'atproto-space-commit')
  return {
    commit: lexToJson(commit),
    star: b64(Buffer.concat(chunks)),
    headers: space.createCommitMacHeaders(commit, { ...request, sharedSecret }).headers,
  }
}

const recordUri = `${SPACE}/${REPO}/${values[0][0]}/${values[0][1]}`
const recordRequest = space.parseMacRequest(space.formatMacRequest('atproto-space-record', ephemeral.did()), 'atproto-space-record')
const sharedSecret = space.decapsulate(author, ephemeral.did())

// Structured field dictionaries, with what structured-headers makes of each: null for a parse error. Left
// out is where it strays from RFC 8941: it writes 1.0 as 1, and a byte sequence as it was spelled.
const fields = [
  '', ' ', 'a=1', '  a=1  ', 'a=1,b=2', 'a=1 , b=2', 'a=1\t,\tb=2', 'a', 'a;x', 'a=?1', 'a=?0', 'a=?1;x=?0', 'a, b;c=1, d=()',
  'a=()', 'a=( )', 'a=(1  2)', 'a=(1 "b" c :ZA==: ?0);x;y=1.5', 'a=(1;x 2;y=3)', 'a=((1))', 'a=(1\t2)', 'a=(1,2)', 'a=(1 2', 'a=(1)b',
  'a=1, a=2', 'a=1, b=2, a=3', 'a=1;x=1;x=2', 'a=1;x=1;y=2;x=3', 'a=1;X=1', 'a=1; x=1', 'a=1 ;x=1', 'a=1;\tx=1', 'a=1;x= 1', 'a= 1', 'a =1',
  '*a=1', 'a*_-.0=1', '-a=1', 'a=*tok', 'a=tok/en:x', 'a=to"k', 'a=a1', 'A=1', 'a=1,', 'a=1,,b=2', ',', 'a=1;',
  'a=0', 'a=-0', 'a=00', 'a=-1', 'a=+1', 'a=--1', 'a=999999999999999', 'a=-999999999999999', 'a=1000000000000000',
  'a=1.', 'a=.1', 'a=1.1.1', 'a=1.123', 'a=1.1234', 'a=0.10', 'a=1.50', 'a=123456789012.1', 'a=1234567890123.1', 'a=1.5e3',
  'a=""', 'a="\\""', 'a="\\\\"', 'a="\\a"', 'a="\x7f"', 'a="\x1f"', 'a="~ "', 'a="', 'a="é"', "a='b'",
  'a=::', 'a=:YQ==:', 'a=:YWJj', 'a=:YW Jj:', 'a=:YW-_:', 'a=:YQ==:;x', 'a=?', 'a=?2', 'a=?1x', 'a=?true',
].map((input) => {
  try {
    return { input, canonical: serializeDictionary(parseDictionary(input)) }
  } catch {
    return { input, canonical: null }
  }
})

const lthash = new space.LtHash().add('one').add('two')

console.log(JSON.stringify({
  signature: { key: holder.did(), audience: REPO, headers: signature },
  kem: { authorPrivateKey: b64(await author.export()), keyShare: ephemeral.did(), sharedSecret: b64(sharedSecret) },
  macRequests: ['atproto-space-commit', 'atproto-space-record'].map((profile) => space.formatMacRequest(profile, ephemeral.did())),
  repo: { ...(await repo(records)), records: records.map((r, i) => ({ path: `${r.collection}/${r.rkey}`, cid: r.cid.toString(), value: lexToJson(values[i][2]) })) },
  emptyRepo: await repo([]),
  record: { uri: recordUri, cid: records[0].cid.toString(), headers: space.createRecordMacHeaders(recordUri, records[0].cid, { ...recordRequest, sharedSecret }).headers },
  lthash: { elements: ['one', 'two'], state: createHash('sha256').update(lthash.state()).digest('base64'), digest: b64(lthash.digest()) },
  fields,
}, null, 2))
