const $ = id => document.getElementById(id);
const clock = iso => iso.slice(11, 23);

// ---------------------------------------------------------------- one ID

let layout;

async function call(path, method = 'POST') {
  const answer = await fetch(path, { method });
  if (answer.status === 204) return null;
  const body = await answer.json();
  if (!answer.ok) throw new Error(body.detail ?? body.title);
  return body;
}

function show(id) {
  $('id').textContent = id.id;
  $('time').textContent = id.time.slice(0, 23).replace('T', ' ') + ' UTC';
  $('node').textContent = id.node;
  $('sequence').textContent = id.sequence;
  $('text').textContent = id.text;

  // The server sends a string. This is what a page would get from a JSON number.
  const rounded = BigInt(Number(id.id));
  const off = rounded - BigInt(id.id);
  $('number').textContent = off === 0n ? `${rounded} (exact this time)` : `${rounded} (off by ${off})`;
  $('number').className = off === 0n ? '' : 'bad';

  const digits = BigInt(id.id).toString(2).padStart(64, '0');
  $('bits').replaceChildren(...[...digits].map((digit, i) => {
    const bit = document.createElement('i');
    const part = i === 0 ? '' : i <= layout.timeBits ? 'time' : i <= layout.timeBits + layout.nodeBits ? 'node' : 'sequence';
    bit.className = part + (digit === '1' ? ' on' : '');
    return bit;
  }));
}

async function attempt(work) {
  try {
    await work();
  } catch (error) {
    $('note').textContent = error.message;
  }
}

const makeOne = () => attempt(async () => {
  layout ??= (await call('/status', 'GET')).layout;
  show(await call('/ids'));
  $('note').textContent = '';
});

const makeBatch = () => attempt(async () => {
  layout ??= (await call('/status', 'GET')).layout;
  const started = performance.now();
  const { ids } = await call('/ids/batch?count=1000');
  const took = performance.now() - started;
  show(await call(`/ids/${ids.at(-1)}`, 'GET'));
  $('note').textContent = `${new Set(ids).size.toLocaleString('en')} different IDs in one request, ${took.toFixed(0)} ms. This is the last one.`;
});

$('make').onclick = makeOne;
$('batch').onclick = makeBatch;
makeBatch();

// ---------------------------------------------------------------- the lab

const offsets = [[0, 'Clock is right'], [-20, 'Clock 20 ms back'], [-3000, 'Clock 3 s back'], [3600000, 'Clock 1 h ahead']];
const notes = {
  issuing: 'Making IDs on its own. Asks the store only to renew.',
  waiting: 'All three numbers are taken. Asks again until one is free.',
  frozen: 'Stopped without warning. It cannot renew, and does not know.',
};
const cards = new Map();

function createCard(name) {
  const card = document.createElement('article');
  card.innerHTML = `
    <header><h3>Process ${name}</h3><span class="state"></span></header>
    <dl><div><dt>Number</dt><dd class="number"></dd></div><div><dt>Fence</dt><dd class="fence"></dd></div><div><dt>Lease</dt><dd class="lease"></dd></div></dl>
    <p class="why"></p>
    <div class="row"><button></button><select aria-label="Clock of process ${name}"></select></div>`;
  const [button, select] = [card.querySelector('button'), card.querySelector('select')];
  select.append(...offsets.map(([value, label]) => new Option(label, value)));
  button.onclick = async () => {
    await call(`/lab/${name}/${button.textContent === 'Freeze' ? 'freeze' : 'thaw'}`);
    refresh();
  };
  select.onchange = () => call(`/lab/${name}/clock?offsetMs=${select.value}`);
  $('processes').append(card);
  cards.set(name, card);
  return card;
}

function showProcess(p) {
  const card = cards.get(p.name) ?? createCard(p.name);
  const set = (selector, text) => { card.querySelector(selector).textContent = text; };
  card.className = `process ${p.state}`;
  set('.state', p.state[0].toUpperCase() + p.state.slice(1));
  set('.number', p.node ?? '-');
  set('.fence', p.fence ?? '-');
  set('.lease', p.node === null ? '-' : p.leaseLeftSeconds > 0 ? `${p.leaseLeftSeconds.toFixed(1)} s` : 'over');
  set('.why', p.reason ?? notes[p.state]);
  set('button', p.state === 'frozen' ? 'Wake' : 'Freeze');
  const select = card.querySelector('select');
  if (document.activeElement !== select) select.value = p.clockOffsetMs;
}

async function refresh() {
  const answer = await fetch('/lab');
  if (!answer.ok) return false;
  const lab = await answer.json();
  $('lab').hidden = false;
  $('issued').textContent = lab.issued.toLocaleString('en');
  $('duplicates').textContent = lab.duplicates;
  $('duplicates').className = lab.duplicates > 0 ? 'bad' : '';
  lab.processes.forEach(showProcess);
  $('tenures').replaceChildren(...lab.tenures.map(t => {
    const row = document.createElement('tr');
    for (const value of [t.node, t.fence, t.process, clock(t.first), clock(t.last), t.ids.toLocaleString('en')]) {
      row.insertCell().textContent = value;
    }
    return row;
  }));
  return true;
}

refresh().then(on => { if (on) setInterval(() => refresh().catch(() => {}), 500); });
