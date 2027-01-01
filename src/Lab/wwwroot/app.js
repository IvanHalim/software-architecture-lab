"use strict";
const $ = selector => document.querySelector(selector);
const designs = {
  script: ["Transaction script", "Follow a vote from the command to the SQL statement in a single method."],
  layered: ["Layered service", "The service owns the workflow. A repository handles database operations."],
  hexagonal: ["Hexagonal architecture", "An application port separates credit decisions from storage."],
  modular: ["Modular monolith", "Reserve credits in one transaction, then deliver the payout through a separate worker."],
  events: ["Event sourcing + CQRS", "Advance the read model independently and replay the fund at an earlier revision."]
};
const paths = {
  script: [
    ["TransactionScript.Submit", "Open a write transaction and load the current votes."],
    ["Policy.AfterVote", "Check eligibility, majority and remaining credits."],
    ["Session.Execute", "Insert the vote and update the request in the same transaction."]],
  layered: [
    ["GrantService.Submit", "Choose the use case and start a unit of work."],
    ["Repository.Load", "Load grants and votes from relational tables."],
    ["Policy.AfterVote", "Determine the new status using the shared rules."],
    ["Repository.Record", "Save the ballot and any status change before commit."]],
  hexagonal: [
    ["GrantHandler.Submit", "Pass the decision function to the storage port."],
    ["IBookStore.Update", "The adapter supplies a consistent snapshot."],
    ["Decisions.Decide", "Turn the vote into one or two immutable facts."],
    ["SqliteBookStore", "Apply those facts and replace the snapshot atomically."]]
};
const faultTips = {
  lostReply: "The provider saves its decision. The local worker stops before acknowledging it.",
  missingDecision: "The provider saves its decision, then the reply loses its paid field. Can the fund release the credits?",
  offlineFirst: "Only G-01 returns HTTP 503. G-02 can pay as soon as the worker selects it.",
  none: "Send the next transfer. A retry uses the same key and retrieves any saved decision.",
  unavailable: "The provider is offline. Credits stay reserved for a later attempt.",
  decline: "A new transfer is declined and credits return to the fund. Existing receipts still win."
};
const reasons = {
  insufficient_credits: "The vote would exceed the available credits. It was rolled back.",
  duplicate_grant: "That request ID is already in use.",
  duplicate_vote: "That member has already voted.",
  closed: "Voting has already closed on the write side. Catch up the projection.",
  invalid_id: "Use letters, digits, hyphens or underscores for the request ID."
};
const messages = {
  Interrupted: "Reply lost. The provider saved a decision.",
  Retry: "The transfer stays reserved for a retry.",
  Unresolved: "No decision confirmed. The fund keeps its current state.",
  Deferred: "Nothing is due yet. Advance the clock to try again.",
  Review: "Manual review required. Check the provider receipt.",
  Resumed: "New retry cycle. The delivery key stays the same.",
  Paid: "Payment confirmed.",
  Released: "Decline confirmed. The credits are available again.",
  Empty: "There are no pending transfers."
};
let design = "modular";
let last, busy = false, noticeTimer;
const logs = {};
const pad = value => String(value).padStart(2, "0");
const members = ["Ayu", "Bima", "Citra", "Deni"];
const openingAmount = out => out.head.grants.find(g => g.id === "G-02").amount;
const escape = value => String(value).replaceAll("&", "&amp;").replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;").replaceAll('"', "&quot;");

function alertUser(message) {
  const notice = $("#notice");
  clearTimeout(noticeTimer);
  notice.textContent = message;
  notice.hidden = false;
  noticeTimer = setTimeout(() => notice.hidden = true, 4700);
}
function summary(input, out) {
  if (out.error) return reasons[out.error] || out.error;
  if (out.delivery) {
    const id = input.id || last?.nextId;
    const message = messages[out.delivery] || out.delivery;
    return [`Tick ${out.tick}`, id, message, out.reason].filter(Boolean).join(" · ");
  }
  switch (input.op) {
    case "advance": return `Advanced to tick ${out.tick}. Queue state · ${out.queueState}.`;
    case "propose": return `${input.member} requested ${input.amount} credits for ${input.id}.`;
    case "vote": return `${input.member} voted ${input.yes ? "Yes" : "No"} on ${input.id}.`;
    case "project": return `Projection caught up to event ${out.cursor}.`;
    case "rebuild": return `Rebuilt ${out.view.grants.length} grant cards from ${out.events.length} events.`;
    case "replay": return `At revision ${input.revision}, ${out.historical.available} credits were available.`;
    default: return out.policy ? `${out.policy} retries · Tick ${out.tick} · ${out.head.reserved} credits reserved.` :
      "Ayu secured 60 credits. Bima needs one more Yes vote for 50.";
  }
}
async function send(input, target = design) {
  if (busy) return;
  busy = true;
  $("#notice").hidden = true;
  document.body.setAttribute("aria-busy", "true");
  try {
    const response = await fetch("/api/" + target, {
      method: "POST", headers: {"Content-Type":"application/json"}, body: JSON.stringify(input)
    });
    const out = await response.json();
    if (!response.ok && response.status !== 409) throw Error(out.error || "Check the request.");
    design = target;
    if (!logs[design] || input.op === "reset") logs[design] = [];
    if (input.op !== "read" || logs[design].length === 0) {
      const text = summary(input, out);
      logs[design].unshift({label:input.op, text, bad: Boolean(out.error)});
      if (out.error) alertUser(text);
    }
    last = out;
    render(out);
  } catch (e) {
    alertUser("Unable to complete this step. " + e.message);
  } finally {
    busy = false;
    document.body.removeAttribute("aria-busy");
  }
}
function card(grant) {
  const voters = members.filter(m => m !== grant.member && !grant.yes.includes(m) && !grant.no.includes(m));
  const id = escape(grant.id);
  const votes = `Yes · ${grant.yes.join(", ") || "—"} &nbsp; / &nbsp; No · ${grant.no.join(", ") || "—"}`;
  const controls = grant.stage === "Pending" ? `<div class="controls" data-id="${id}">
    <select aria-label="Voter for ${id}">${voters.map(m => `<option>${m}</option>`).join("")}</select>
    <button class="vote yes" data-vote="yes">Yes</button><button class="vote" data-vote="no">No</button></div>` : "";
  return `<article class="grant"><div class="grantHead"><span class="id">${id}</span>
    <b>${grant.member} · ${grant.amount} credits</b><span class="tag ${grant.stage}">${grant.stage}</span></div>
    <p class="note">${votes}</p>${controls}</article>`;
}
function render(out) {
  $("#title").textContent = designs[design][0];
  $("#intro").textContent = designs[design][1];
  document.querySelectorAll("#designs button").forEach(b =>
    b.setAttribute("aria-current", String(b.dataset.mode === design)));
  const fields = ["available", "reserved", "paid"];
  $("#source").textContent = design === "events" ? "Query view · 100 credits" : "100 credits";
  $("#balance").innerHTML = `<div class="stats">${fields.map(k =>
    `<div><b>${out.view[k]}</b><small class="${k}"></small>${k[0].toUpperCase()+k.slice(1)}</div>`
  ).join("")}</div><div class="bar">${fields.filter(k => out.view[k]).map(k =>
    `<span class="${k}" style="flex:${out.view[k]}"></span>`).join("")}</div>`;
  $("#grants").innerHTML = out.view.grants.map(card).join("");
  if (design === "modular") renderQueue(out);
  else if (design === "events") renderEvents(out);
  else renderPath(out);
  $("#history").innerHTML = logs[design].slice(0,6).map(item =>
    `<div class="log ${item.bad ? "bad" : ""}"><code>${item.label}</code>${escape(item.text)}</div>`).join("");
}
function transferRow(row, out) {
  const id = escape(row.transfer.grantId);
  const stage = out.head.grants.find(g => g.id === row.transfer.grantId).stage;
  const status = row.done ? stage : row.review ? "Manual review" : `Due at tick ${row.nextTick}`;
  const cycle = out.policy === "Scheduled" ? ` total · ${row.cycleAttempts} of 3 this cycle` : "";
  const actions = row.actions.filter(op => op === "reconcile" || op === "resume").map(op => {
    const label = op === "resume" ? "Resume" : "Reconcile";
    return `<button class="soft" data-op="${op}" data-id="${id}" aria-label="${label} ${id}">${label}</button>`;
  });
  return `<section class="transfer">
    <div class="row"><h3>${id} · ${row.transfer.amount} credits</h3>
      <span class="${row.review ? "warning" : ""}">${status}</span></div>
    <div class="row"><span>Delivery attempts</span><b>${row.attempts}${cycle}</b></div>
    ${row.lastFailure ? `<p class="warning">Last failure · ${escape(row.lastFailure)}</p>` : ""}
    <div class="row stamp"><span>Key</span><code>${escape(row.transfer.key)}</code></div>
    ${row.review ? "<p>Reconcile checks the receipt without sending a payment. Resume allows three more attempts with this key.</p>" : ""}
    <div class="actions">${actions.join("")}</div></section>`;
}
function renderQueue(out) {
  const next = out.outbox.find(row => row.transfer.grantId === out.nextId);
  let state = out.queueState;
  if (next) state += ` · ${escape(out.nextId)} next`;
  if (state === "Deferred") {
    const waiting = out.outbox.filter(row => row.nextTick != null);
    state += ` · due at tick ${Math.min(...waiting.map(row => row.nextTick))}`;
  }
  const first = next?.attempts === 0 && out.outbox.length === 1;
  const selected = openingAmount(out) === 40 ? "offlineFirst" : first ? "lostReply" : "none";
  const label = next?.attempts ? "Retry transfer" : "Dispatch transfer";
  const showReason = out.reason && !out.outbox.some(row => row.lastFailure === out.reason);
  const focus = document.activeElement.id;
  $("#panel").innerHTML = `<div class="kicker">Experiment 04 &nbsp; / &nbsp; Outbox</div>
    <div class="row"><h2>Payout worker</h2><button class="soft" id="change">Change setup</button></div>
    <div class="row clock"><p>${out.policy} retries · Tick ${out.tick}</p><button class="soft" id="advance">Advance 1 tick</button></div>
    <div class="box">
      <div class="row"><span>Queue</span><b id="queueState" tabindex="-1">${state}</b></div>
      <div class="row"><span>Provider receipts</span><b>${out.receipts ?? "Remote ledger"}</b></div>
    </div>
    <div ${next ? "" : "hidden"}>
      <label for="fault">Delivery condition</label><select id="fault" aria-describedby="tip">
        <option value="lostReply">Lose reply after commit</option><option value="none">Normal delivery</option>
        <option value="missingDecision">Omit paid after commit</option>
        <option value="offlineFirst">G-01 returns HTTP 503</option>
        <option value="unavailable">Provider offline</option><option value="decline">Provider declines</option></select>
      <p class="tip" id="tip"></p>
      <button id="dispatch" class="primary" ${next ? "" : "disabled"}>${label} &nbsp; →</button></div>
    ${showReason ? `<p class="note warning">${escape(out.reason)}</p>` : ""}
    ${out.outbox.map(row => transferRow(row, out)).join("")}`;
  $("#change").onclick = openSetup;
  $("#advance").onclick = () => send({op:"advance"});
  $("#fault").value = selected;
  $("#fault").onchange = () => $("#tip").textContent = faultTips[$("#fault").value];
  $("#fault").onchange();
  $("#dispatch").onclick = () => send({op:"dispatch", fault:$("#fault").value});
  document.querySelectorAll(".actions button").forEach(button =>
    button.onclick = () => send({op:button.dataset.op, id:button.dataset.id}));
  if (focus === "advance") $("#advance").focus({preventScroll:true});
  if (focus === "dispatch") $(next ? "#dispatch" : "#queueState").focus({preventScroll:true});
}
function renderEvents(out) {
  const max = out.events.at(-1)?.revision || 0;
  const lag = out.events.length - out.cursor;
  $("#panel").innerHTML = `<div class="kicker">Experiment 05 &nbsp; / &nbsp; CQRS</div>
    <h2>Projection lag · ${lag}</h2><p>Try a Yes vote on G-02 before catching up. The write side checks the full stream.</p>
    <div class="box"><div class="row"><span>Write side available</span><b>${out.head.available} credits</b></div>
    <div class="row"><span>Events applied</span><b>${out.cursor} / ${out.events.length}</b></div></div>
    <div class="pair"><button class="primary" id="project">Catch up</button><button class="soft" id="rebuild">Rebuild</button></div>
    <div class="events">${out.events.slice().reverse().map(e => `<div class="row">
    <span class="stamp">${pad(e.position)} · r${e.revision}</span>${e.fact.kind} <span class="stamp">${escape(e.fact.id)}</span></div>`).join("")}</div>
    <hr><label for="rev">Historical revision <b id="revision"></b></label>
    <input type="range" id="rev" min="0" max="${max}" value="${Math.max(0,max-1)}">
    <button class="soft" id="replay">Replay revision</button>
    <p class="note" id="past"></p>`;
  $("#rev").oninput = () => $("#revision").textContent = $("#rev").value;
  $("#rev").oninput();
  $("#project").onclick = () => send({op:"project"});
  $("#rebuild").onclick = () => send({op:"rebuild"});
  $("#replay").onclick = async () => {
    const revision = Number($("#rev").value);
    await send({op:"replay", revision});
    if (!last.historical) return;
    $("#rev").value = revision;
    $("#rev").oninput();
    const h = last.historical;
    $("#past").textContent = `At revision ${revision} · ${h.grants.length} requests, ${h.available} free, ${h.reserved} reserved.`;
  };
}
function renderPath(out) {
  const grant = out.head.grants.find(g => g.id === "G-02");
  const voters = members.filter(m => m !== grant.member && !grant.yes.includes(m) && !grant.no.includes(m));
  $("#panel").innerHTML = `<div class="kicker">Experiment ${pad(Object.keys(designs).indexOf(design)+1)} &nbsp; / &nbsp; Control flow</div>
    <h2>Follow a vote</h2>
    ${paths[design].map(([name,desc],i) => `<div class="step"><span class="index">${i+1}</span><div>
    <strong>${name}</strong><p>${desc}</p></div></div>`).join("")}
    <hr><p class="tip">Try to reserve another 50 credits. Which decision prevents an overdraft?</p>
    <button id="try" class="primary" ${grant.stage === "Pending" && voters.length ? "" : "disabled"}>Vote Yes on G-02 &nbsp; →</button>`;
  $("#try").onclick = () => send({op:"vote",id:"G-02",member:voters.at(-1),yes:true});
}
$("#designs").innerHTML = Object.entries(designs).map(([key],i) =>
  `<button data-mode="${key}"><span class="index">${pad(i+1)}</span>${["Script","Layered","Hexagonal","Modular","Event sourcing"][i]}</button>`
).join("");
$("#designs").onclick = e => {
  const button = e.target.closest("button[data-mode]");
  if (button) send({op:"read"}, button.dataset.mode);
};
$("#grants").onclick = e => {
  const b = e.target.closest("button[data-vote]");
  if (!b) return;
  const parent = b.closest(".controls");
  send({op:"vote", id:parent.dataset.id, member:parent.querySelector("select").value, yes:b.dataset.vote === "yes"});
};
$("#new").onclick = () => {
  if (!last) return;
  const form = $("#proposal");
  form.reset();
  let next = 3;
  while (last.head.grants.some(g => g.id === "G-" + pad(next))) next++;
  form.elements.id.value = "G-" + pad(next);
  $("#create").showModal();
};
$("#proposal").onsubmit = e => {
  e.preventDefault();
  const fields = new FormData(e.target);
  $("#create").close();
  send({op:"propose",id:fields.get("id"),member:fields.get("member"),amount:Number(fields.get("amount"))});
};
$("#inspect").onclick = () => {
  $("#json pre").textContent = JSON.stringify(last,null,2);
  $("#json").showModal();
};
document.querySelectorAll("[data-close]").forEach(b => b.onclick = () => b.closest("dialog").close());
function openSetup() {
  $("#policy").value = last.policy.toLowerCase();
  $("#opening").value = openingAmount(last);
  $("#setup").showModal();
}
$("#scenario").onsubmit = e => {
  e.preventDefault();
  $("#setup").close();
  send({op:"reset", policy:$("#policy").value, amount:Number($("#opening").value)});
};
$("#reset").onclick = () => design === "modular" && last ? openSetup() : send({op:"reset"});
send({op:"read"});
