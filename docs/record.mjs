import { writeFile } from 'node:fs/promises'
const base = (process.argv[2] || 'http://127.0.0.1:5157') + '/api/shows'
const newShow = await fetch(base, { method: 'POST' })
if (newShow.status !== 201) throw new Error('show failed')
const { showId } = await newShow.json()
const showURL = base + '/' + showId
async function request(buyerId, keyBuyer = buyerId, lookup = false) {
  const start = performance.now()
  const response = await fetch(
    showURL + '/bookings' + (lookup ? '/lookup' : ''),
    {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        'idempotency-key': 'order-' + keyBuyer,
      },
      body: JSON.stringify({ buyerId }),
    },
  )
  const body = await response.json()
  const ms = Number((performance.now() - start).toFixed(2))
  const replayed = response.headers.get('idempotency-replayed')
  return {
    status: response.status,
    body,
    ms,
    ...(replayed == null ? {} : { replayed: replayed === 'true' }),
  }
}
const attempts = await Promise.all(
  Array.from({ length: 20 }, (_, i) =>
    request('buyer-' + String(i + 1).padStart(2, '0')),
  ),
)
const sales = attempts.filter((r) => r.status === 201)
if (
  sales.length !== 1 ||
  attempts.filter((r) => r.status === 409 && r.body.outcome === 'sold_out')
    .length !== 19
) {
  throw new Error(
    'Expected one sale and nineteen declines. Leaving the previous recording intact.',
  )
}
const winner = sales[0].body.buyerId
const lookup = await request(winner, winner, true)
const retry = await request(winner)
const mismatch = await request('another-buyer', winner)
const show = await (await fetch(showURL)).json()
if (
  show.attempts !== 20 ||
  lookup.status !== 200 ||
  retry.status !== 201 ||
  !retry.replayed ||
  mismatch.status !== 409 ||
  mismatch.body.error !== 'key_reused' ||
  [sales[0], lookup, retry].some((r) => r.body.bookingId !== show.bookingId)
) {
  throw new Error(
    'The follow-up responses do not agree with the recorded sale.',
  )
}
console.log(
  'Receipts',
  show.attempts,
  winner,
  attempts.filter((r) => r.status === 409).length,
  'declines,',
  lookup.status,
  retry.status,
  retry.replayed,
  mismatch.status,
  mismatch.body.error,
)
await writeFile(
  'showcase/race.js',
  'const race = ' +
    JSON.stringify({ show, attempts, lookup, retry, mismatch }, null, 2) +
    ';\n',
)
