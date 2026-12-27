"use strict";

const byId = id => document.getElementById(id);
const buyers = byId("buyers");
const run = byId("run");
const replay = byId("replay");
const retry = byId("retry");
const modal = byId("modal");
let attempts = [];
let show = null;
let busy = false;
let selected = null;

for (const [index, letter] of Array.from("ABCDEFGH").entries()) {
  const row = document.createElement("div");
  row.className = "seat-row";
  row.style.setProperty("--index", index);
  row.textContent = letter;
  for (let n = 1; n <= 12; n++) {
    const seat = document.createElement("i");
    if (letter === "D" && n === 7) seat.className = "last";
    row.append(seat);
  }
  row.append(letter);
  byId("seats").append(row);
}

function prepare() {
  show = null;
  byId("ledger").replaceChildren();
  attempts = Array.from({ length: Number(buyers.value) }, (_, i) => {
    const number = String(i + 1).padStart(2, "0");
    const label = "Buyer " + number;
    const button = document.createElement("button");
    const status = document.createElement("b");
    button.append(label, status);
    button.disabled = true;
    byId("ledger").append(button);
    const attempt = { button, status, label, buyerId: "buyer-" + number };
    button.addEventListener("click", () => inspect(attempt));
    return attempt;
  });
  byId("notice").textContent = "Replays use the original idempotency key.";
  paint();
}

function setBusy(value) {
  busy = value;
  buyers.disabled = run.disabled = retry.disabled = busy;
  run.querySelector("span").textContent = busy ? "Sending…" : show ? "Run again" : "Run race";
  paint();
}

function paint() {
  let complete = 0;
  let declined = 0;
  let errors = 0;
  const booked = attempts.filter(a => a.result === "booked");
  for (const a of attempts) {
    a.button.disabled = busy || !a.result;
    a.button.dataset.result = a.result || "";
    a.status.textContent = a.result ? (a.code ? "HTTP " + a.code : "Offline") : busy ? "Sending" : "Waiting";
    if (a.result) complete++;
    if (a.result === "sold_out") declined++;
    if (a.result === "error") errors++;
  }

  const winner = booked[0];
  byId("completed").textContent = complete + " of " + attempts.length;
  byId("holder").textContent = winner?.label || (busy ? "Pending" : "Unclaimed");
  byId("receipt").textContent = winner ? "ID " + winner.body.bookingId.slice(0, 8) : "Awaiting a booking";
  byId("receipt").title = winner?.body.bookingId || "";
  byId("occupancy").textContent = (winner ? "96" : "95") + " / 96 occupied";
  byId("legend-seat").textContent = winner ? "D07 booked" : "D07 available";
  byId("state").textContent = busy ? "Sending" : errors ? "Retry errors" : winner ? "Booked" : "Ready";
  byId("booked").textContent = booked.length;
  byId("declined").textContent = declined;
  byId("errors").textContent = errors;
  replay.disabled = busy || !winner;
  document.body.classList.toggle("sold", Boolean(winner));
  document.body.classList.toggle("running", busy && !winner);
}

async function send(a) {
  try {
    const response = await fetch(a.url, {
      method: "POST",
      headers: { "Content-Type": "application/json", "Idempotency-Key": a.key },
      body: JSON.stringify({ buyerId: a.buyerId }),
      signal: AbortSignal.timeout(15000)
    });
    a.code = response.status;
    a.replayed = response.headers.get("Idempotency-Replayed");
    a.body = await response.json();
    a.result = a.code === 201 && a.body.outcome === "booked" ? "booked"
      : a.code === 409 && a.body.outcome === "sold_out" ? "sold_out" : "error";
  } catch (error) {
    a.code = null;
    a.replayed = null;
    a.result = "error";
    a.body = { error: error.message };
  }
  if (!a.first && a.result !== "error") {
    a.first = { code: a.code, body: JSON.stringify(a.body) };
  }
}

async function race() {
  if (busy) return;
  prepare();
  setBusy(true);
  byId("notice").textContent = "Opening a new show…";
  try {
    const response = await fetch("/api/shows", { method: "POST", signal: AbortSignal.timeout(10000) });
    if (response.status !== 201) throw new Error("Unable to create a show.");
    show = await response.json();
    byId("notice").textContent = "Waiting for all buyers to finish…";
    // A browser queues connections per origin. Vary who enters that queue first.
    const queue = [...attempts];
    for (let i = queue.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1));
      [queue[i], queue[j]] = [queue[j], queue[i]];
    }
    await Promise.all(queue.map(async a => {
      a.key = "order-" + a.buyerId;
      a.url = "/api/shows/" + show.showId + "/bookings";
      await send(a);
      paint();
    }));
    const errors = attempts.filter(a => a.result === "error").length;
    const wins = attempts.filter(a => a.result === "booked").length;
    byId("notice").textContent = errors
      ? "Select a failed request below to retry it."
      : wins === 1 ? "Retry the sale to check the booking ID." : "Unexpected sale count. Check the responses.";
  } catch {
    byId("notice").textContent = "Could not start the show. Check the API and try again.";
  } finally {
    setBusy(false);
  }
}

function openDialog(title, guide) {
  byId("dialog-title").textContent = title;
  byId("api").hidden = !guide;
  byId("detail").hidden = guide;
  if (!modal.open) modal.showModal();
}

function inspect(a, note = "") {
  selected = a;
  byId("request").textContent = [
    "POST " + a.url,
    "Idempotency-Key: " + a.key,
    "",
    JSON.stringify({ buyerId: a.buyerId })
  ].join("\n");
  byId("response").textContent = [
    a.code ? "HTTP " + a.code : "No HTTP response",
    a.replayed === null ? "" : "Idempotency-Replayed: " + a.replayed,
    "",
    JSON.stringify(a.body, null, 2)
  ].join("\n");
  byId("retry-note").textContent = note;
  openDialog(a.label, false);
}

async function repeat(a) {
  if (busy || !a) return;
  const original = a.first;
  setBusy(true);
  await send(a);
  setBusy(false);
  const matches = a.replayed === "true" && a.code === original?.code &&
    JSON.stringify(a.body) === original?.body;
  const note = a.result === "error" ? "Retry failed. You can try the same request again."
    : !original ? "Request recovered."
    : matches ? "Replayed. Same status and response body." : "Response differed from the original.";
  byId("notice").textContent = note;
  if (modal.open && selected === a) inspect(a, note);
}

run.addEventListener("click", race);
buyers.addEventListener("change", () => { prepare(); setBusy(false); });
replay.addEventListener("click", () => repeat(attempts.find(a => a.result === "booked")));
retry.addEventListener("click", () => repeat(selected));
byId("guide").addEventListener("click", () => {
  selected = null;
  openDialog("Booking API", true);
});
modal.querySelector(".close").addEventListener("click", () => modal.close());
modal.addEventListener("click", event => {
  if (event.target === modal) {
    const box = modal.getBoundingClientRect();
    if (event.clientX < box.left || event.clientX > box.right ||
        event.clientY < box.top || event.clientY > box.bottom) modal.close();
  }
});
prepare();
