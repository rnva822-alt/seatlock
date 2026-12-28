'use strict';

// The recording contains elapsed durations, not a shared high-resolution
// clock. Reorder the playback only. Keep buyer positions fixed by ID.
const get = id => document.getElementById(id);
const orders = race.attempts;
const timeline = [...orders].sort((a, b) => a.ms - b.ms);
const winner = orders.find(order => order.status === 201);
const tabs = [...get('modes').querySelectorAll('button')];
const count = orders.length;
let position = count;
let selection = winner;
let mode = 'booking';
let timer = null;

const seats = orders.map(order => {
  const button = document.createElement('button');
  button.className = 'buyer';
  button.type = 'button';
  button.innerHTML = `
    <svg viewBox="0 0 64 56" aria-hidden="true">
      <rect class="cushion" x="7" y="2" width="50" height="46" rx="10"/>
      <path class="glint" d="M10 20V12Q10 5 17 5H47Q54 5 54 12V20" stroke-width="2"/>
      <path class="side" d="M7 21H11V39H53V21H57V48H7Z"/>
      <rect class="cushion" x="1" y="24" width="9" height="25" rx="4.5"/>
      <rect class="cushion" x="54" y="24" width="9" height="25" rx="4.5"/>
      <rect class="cushion" x="7" y="39" width="50" height="14" rx="6"/>
      <path class="side" d="M7 44Q8 49 15 49H49Q56 49 57 44V47Q57 54 50 54H14Q7 54 7 47Z"/>
      <path d="M15 41H49" class="glint" stroke-width="2" stroke-linecap="round"/>
    </svg>
    <span class="number"></span>`;
  button.querySelector('.number').textContent = order.body.buyerId.split('-').pop();
  button.addEventListener('click', () => inspect(order));
  get('buyers').appendChild(button);
  return button;
});

function inspect(order) {
  pause();
  selection = order;
  mode = 'booking';
  render();
}

function setMode(next) {
  pause();
  mode = next;
  render();
}

function showResponse() {
  const pending = !selection;
  const response = pending ? null : mode === 'booking' ? selection : race[mode];
  const holder = winner.body.buyerId;
  const code = get('http');
  get('match').hidden = true;
  get('replay-header').hidden = !response?.replayed;
  get('url').textContent = '/api/shows/' + race.show.showId + '/bookings' +
    (mode === 'lookup' ? '/lookup' : '');
  get('method').textContent = 'POST';
  get('body').textContent = pending ? 'Waiting for the first response…' :
    JSON.stringify(response.body, null, 2);
  get('duration').textContent = pending ? '' : response.ms.toFixed(2) + ' ms';
  code.dataset.state = pending ? 'pending' : response.status === 409 ? 'rejected' : 'accepted';
  code.textContent = pending ? '20 requests' : 'HTTP ' + response.status + ' ' +
    ({200: 'OK', 201: 'Created', 409: 'Conflict'}[response.status] || '');

  let title;
  let text;
  if (pending) {
    title = 'The box office opens';
    text = 'All buyers requested the same seat using a different key for each order.';
  } else if (mode === 'booking') {
    const won = selection === winner;
    title = selection.body.buyerId + (won ? ' got the seat' : ' missed out');
    text = won
      ? 'The API stored the winning receipt. Select any other buyer to inspect their recorded response.'
      : 'The seat was already taken. This buyer’s receipt records a decline, with no booking ID.';
  } else if (mode === 'mismatch') {
    title = 'Same key, different buyer';
    text = 'The request used order-' + holder + ' for another-buyer. The API rejected the mismatch and kept the original booking.';
  } else {
    const lookup = mode === 'lookup';
    title = lookup ? 'Find the original receipt' : 'One booking, two replies';
    text = lookup
      ? 'The read-only lookup checks the buyer and key. It returns the saved receipt without attempting another purchase.'
      : holder + ' sent the same order again. The replay header explains why the API returned the original 201.';
    const keys = Object.keys(winner.body);
    const same = keys.length === Object.keys(response.body).length &&
      keys.every(key => response.body[key] === winner.body[key]);
    get('match').hidden = false;
    get('match').textContent = same
      ? '✓ Same response body and booking ID'
      : 'The response body differs from the original.';
  }
  get('title').textContent = title;
  get('explain').textContent = text;
}

function render() {
  const visible = new Set(timeline.slice(0, position));
  const complete = position === count;
  const booked = visible.has(winner);
  const running = timer !== null;
  seats.forEach((button, i) => {
    const order = orders[i];
    const seen = visible.has(order);
    const phase = !seen ? 'waiting' : order === winner ? 'winner' : 'declined';
    button.classList.toggle('arrived', button.dataset.state === 'waiting' && seen);
    button.dataset.state = phase;
    button.disabled = !seen;
    button.setAttribute('aria-pressed', String(mode === 'booking' && order === selection));
    const details = seen ? 'HTTP ' + order.status + ' · ' + order.ms.toFixed(2) + ' ms' : 'pending';
    button.title = order.body.buyerId + ' · ' + details;
    button.setAttribute('aria-label', button.title);
  });
  get('booked').textContent = Number(booked) + ' booked';
  get('declined').textContent = (position - Number(booked)) + ' sold out';
  get('seat').textContent = race.show.seat;
  get('admit').textContent = booked ? 'Admit one' : 'Pending';
  get('holder').disabled = !booked;
  get('holder').textContent = booked ? winner.body.buyerId : 'Unclaimed';
  get('serial').textContent = booked ? 'ID ' + winner.body.bookingId.slice(0, 8) : 'Awaiting sale';
  get('holder').title = booked ? 'View receipt ' + winner.body.bookingId : '';
  get('seek').value = position;
  get('progress').textContent = String(position).padStart(2, '0') + ' / ' + count;
  get('finish').disabled = complete;
  get('play').querySelector('span').textContent = running ? 'Pause' : complete ? 'Replay race' : 'Resume';
  get('play-icon').setAttribute('d', running ? 'M4 2H8V18H4ZM12 2H16V18H12Z' : 'M4 2L18 10L4 18Z');
  tabs.forEach(tab => {
    tab.disabled = !complete && tab.dataset.mode !== 'booking';
    tab.setAttribute('aria-pressed', String(mode === tab.dataset.mode));
  });
  showResponse();
}

function pause() {
  clearInterval(timer);
  timer = null;
}

function seek(target) {
  position = target;
  mode = 'booking';
  if (target === count) pause();
  selection = target === count ? winner : timeline[target - 1];
  render();
}

get('play').addEventListener('click', () => {
  if (timer !== null) {
    pause();
    render();
    return;
  }
  timer = setInterval(() => seek(position + 1), 210);
  if (position === count) seek(0);
  else render();
});
get('seek').max = count;
get('seek').addEventListener('input', e => {
  pause();
  seek(Number(e.target.value));
});
get('finish').addEventListener('click', () => seek(count));
get('holder').addEventListener('click', () => inspect(winner));
tabs.forEach(tab => tab.addEventListener('click', () => setMode(tab.dataset.mode)));
render();
