// Rule-based particle diagnosis (no AI model): reads the report a particle conversion saves (<name>.particlereport.json)
// and turns it into a short, ordered list of what is wrong, why it shows up that way and where to look.
// It only knows the problems that have a rule below, and it says so when a report has nothing it can explain.
const fs = require('fs')
const path = require('path')

const RANK = { 'NOT CONVERTED': 0, INACCURATE: 1, APPROXIMATE: 2, MATCHES: 3 }

// Row label (start of the "what" text in the report) -> what the player sees, and where to look
const ROW_RULES = [
  ['particle lifetime', 'Particles live for a different time, so the effect ends too early or lingers.', 'Lifetime'],
  ['spawn rate', 'The effect is thinner or denser than in Unreal.', 'Spawn'],
  ['burst particles', 'Each burst has a different number of particles.', 'Spawn'],
  ['most particles alive', 'The particle cap differs from the peak Unreal reached, so the effect can look sparse.', 'Max Particles'],
  ['start size', 'Particles start bigger or smaller than in Unreal.', 'Size'],
  ['loop length', 'The effect repeats at a different interval.', 'Looping'],
  ['simulation space', 'Particles follow the emitter in one engine and stay in the world in the other, so moving the prefab looks different.', 'Simulation Space'],
  ['brightest colour', 'Colours are dimmer or brighter than Unreal (a capped or averaged peak).', 'Color'],
  ['renderers drawn', 'A renderer was hidden, unsupported or left out, so part of the effect is not drawn.', 'Renderer'],
  ['starting speed', 'Particles leave the emitter at the wrong speed, or do not move at all.', 'Velocity'],
  ['distance travelled', 'Particles drift, fall or fly the wrong distance over their life, which is what makes an effect look static.', 'Velocity over Lifetime'],
  ['per-particle motion spread', 'Particles move together instead of spreading apart on their own paths.', 'Velocity over Lifetime'],
  ['starting rotation', 'Particles are not turned the way Unreal turns them when they are born.', 'Rotation'],
  ['turn over life', 'Particles do not spin or turn over their life like in Unreal.', 'Rotation over Lifetime'],
  ['mesh spin', 'Mesh particles spin differently, or not at all.', 'Rotation over Lifetime']
]

const KIND_NOTES = {
  UNSUPPORTED: 'Unity has no equivalent, so this part is not in the prefab.',
  MISSING: 'Information the converter needed was not available, so this part is left out or defaulted.',
  LOSS: 'This value is fitted or averaged instead of copied.'
}

function ruleFor(what) {
  const w = String(what || '').toLowerCase()
  return ROW_RULES.find(r => w.startsWith(r[0])) || null
}

// The rule's sentence and the row's own note can say the same thing; keep the second only when it adds something
function joinWhy(ruleText, note) {
  const a = String(ruleText || '').trim(), b = String(note || '').trim()
  if (!b) return a
  if (!a) return b
  return a.toLowerCase().includes(b.toLowerCase().slice(0, 30)) ? a : a + ' ' + b
}


// ---- Unity readback: the numbers Unity measured on the BUILT prefab (saved by the app as <name>.unityreadback.txt) against the
// numbers the converter measured when it played the effect in Unreal (the COMPARE Unreal lines in <name>.particlediag.txt).
const COMPARE_LINE = /COMPARE (Unreal|Unity) (.+?) t=([\d.]+)s: (\d+) alive(.*)$/
const norm = n => String(n).toLowerCase().replace(/[^a-z0-9]/g, '')
function parseCompare(text, who) {
  const out = new Map()
  for (const line of String(text || '').split(/\r?\n/)) {
    const m = line.match(COMPARE_LINE)
    if (!m || m[1] !== who) continue
    const spread = m[5].match(/spread ([\d.]+) x ([\d.]+) x ([\d.]+) m/)
    const size = m[5].match(/mean size ([-\d.e+]+(?: x [-\d.e+]+)*)/)
    out.set(norm(m[2]) + '|' + Number(m[3]), {
      name: m[2], t: Number(m[3]), alive: Number(m[4]),
      spread: spread ? [Number(spread[1]), Number(spread[2]), Number(spread[3])] : null,
      size: size ? size[1].split(' x ').map(Number) : null
    })
  }
  return out
}
const near = (a, b, rel, abs) => Math.abs(a - b) <= Math.max(abs, rel * Math.max(Math.abs(a), Math.abs(b)))
const f2 = v => (Math.abs(v) >= 100 ? v.toFixed(0) : Number(v.toPrecision(3))).toString()

// The Unreal mesh sizes are written in Unreal's axes (x, y, z with z up) and without the renderer's own mesh scale.
// Unity measures x, up, depth with that scale applied, so convert before comparing. Also works on reports already saved
function unrealCompare(base) {
  const text = fs.readFileSync(base + '.particlediag.txt', 'utf8')
  const out = parseCompare(text, 'Unreal')
  const mesh = new Set(text.split(/\r?\n/).filter(l => l.includes('(particle mesh scale')).map(l => { const m = l.match(COMPARE_LINE); return m ? norm(m[2]) : '' }))
  const scales = new Map()
  const walk = o => {
    if (!o || typeof o !== 'object') return
    if (o.name && Array.isArray(o.renderers)) {
      const r = o.renderers.find(x => x && x.type === 'Mesh' && Array.isArray(x.meshScale))
      if (r) scales.set(norm(o.name), r.meshScale.map(Math.abs))
    }
    Object.values(o).forEach(walk)
  }
  try { walk(JSON.parse(fs.readFileSync(base + '.propspec.json', 'utf8'))) } catch (e) {}
  for (const row of out.values()) {
    const key = norm(row.name)
    if (!mesh.has(key) || !row.size || row.size.length !== 3) continue
    const s = scales.get(key) || [1, 1, 1]
    row.size = [row.size[0] * s[0], row.size[2] * s[2], row.size[1] * s[1]]
  }
  return out
}

function readback(dir, reportFile) {
  const base = reportFile.replace(/\.particlereport\.json$/i, '')
  const diagFile = base + '.particlediag.txt', rbFile = base + '.unityreadback.txt'
  if (!fs.existsSync(rbFile)) return { state: 'none' }
  if (!fs.existsSync(diagFile)) return { state: 'none' }
  // A readback older than the report belongs to an earlier conversion
  if (fs.statSync(rbFile).mtimeMs < fs.statSync(reportFile).mtimeMs - 2000) return { state: 'stale' }
  const un = unrealCompare(base)
  const uy = parseCompare(fs.readFileSync(rbFile, 'utf8'), 'Unity')
  if (!un.size || !uy.size) return { state: 'empty', unreal: un.size, unity: uy.size }
  const rows = []
  const missing = new Set()
  for (const [key, a] of un) {
    const b = uy.get(key)
    if (!b) { missing.add(a.name); continue }
    const add = (what, u, y, ok) => rows.push({ emitter: a.name, t: a.t, what, unreal: u, unity: y, status: ok ? 'ok' : 'differs' })
    add('particles alive', String(a.alive), String(b.alive), near(a.alive, b.alive, 0.25, 2))
    if (a.spread && b.spread) add('spread (x, up, depth, m)', a.spread.map(f2).join(' x '), b.spread.map(f2).join(' x '), a.spread.every((v, i) => near(v, b.spread[i], 0.25, 0.05)))
    if (a.size && b.size && a.size.length === b.size.length) add('mean size', a.size.map(f2).join(' x '), b.size.map(f2).join(' x '), a.size.every((v, i) => near(v, b.size[i], 0.25, 0.005)))
  }
  const names = new Set(Array.from(un.values()).map(x => x.name))
  return {
    state: 'ok', rows, checked: rows.length, agree: rows.filter(r => r.status === 'ok').length,
    notInUnity: Array.from(missing).filter(n => !Array.from(uy.values()).some(x => norm(x.name) === norm(n))), emitters: names.size
  }
}

const RB_RULES = {
  'particles alive': ['The built prefab has a different number of particles alive at this moment, so it looks thinner, denser or ends at a different time.', 'Unity Particle System > Emission, Lifetime and Max Particles'],
  'spread': ['The particles cover a different area than in Unreal, so the effect is wider, narrower or not moving the same way.', 'Unity Particle System > Shape and Velocity over Lifetime'],
  'mean size': ['The particles are a different size on screen than in Unreal at this moment.', 'Unity Particle System > Size and Size over Lifetime']
}
function readbackFindings(rb) {
  if (!rb || rb.state !== 'ok') return []
  const by = new Map()
  for (const r of rb.rows) {
    if (r.status !== 'differs') continue
    const key = r.emitter + '|' + r.what
    if (!by.has(key)) by.set(key, [])
    by.get(key).push(r)
  }
  const out = []
  for (const [key, list] of by) {
    const [emitter, what] = key.split('|')
    const rule = RB_RULES[Object.keys(RB_RULES).find(k => what.startsWith(k))] || ['', 'Compare the values in the report']
    out.push({
      emitter, severity: 1, readback: true,
      title: 'Read back from the built prefab, ' + what + ': ' + list.slice(0, 3).map(r => 'at ' + r.t + ' s Unreal ' + r.unreal + ', Unity ' + r.unity).join('; ') + (list.length > 3 ? '; and ' + (list.length - 3) + ' more moments' : ''),
      why: rule[0], where: rule[1]
    })
  }
  return out
}

function findings(rep) {
  const out = []
  for (const e of rep.emitters || []) {
    if (e.verdict === 'NOT CONVERTED') {
      const why = (e.issues || []).find(i => /not converted/i.test(i.text))
      out.push({ emitter: e.name, severity: 0, title: 'The emitter is missing from the Unity prefab', why: why ? why.text : 'The converter could not build it.', where: 'Check the converter log for this emitter name' })
      continue
    }
    for (const r of e.compare || []) {
      if (r.status !== 'differs') continue
      const rule = ruleFor(r.what)
      out.push({
        emitter: e.name, severity: 1,
        title: r.what + ': Unreal ' + r.unreal + ', Unity ' + r.unity,
        why: joinWhy(rule ? rule[1] : '', r.why),
        where: rule ? 'Unity Particle System > ' + rule[2] : 'Compare the Unreal and Unity values in the report'
      })
    }
    for (const i of e.issues || []) {
      if (i.kind === 'UNSUPPORTED' || i.kind === 'MISSING') out.push({ emitter: e.name, severity: 1, title: i.text, why: KIND_NOTES[i.kind], where: 'Not fixable in the prefab; it needs converter support' })
      else if (i.kind === 'LOSS') out.push({ emitter: e.name, severity: 2, title: i.text, why: KIND_NOTES.LOSS, where: 'The report lists the original values' })
    }
    for (const r of e.compare || []) {
      if (r.status !== 'approx') continue
      const rule = ruleFor(r.what)
      out.push({ emitter: e.name, severity: 2, title: r.what + ': ' + r.why, why: rule ? rule[1] : '', where: rule ? 'Unity Particle System > ' + rule[2] : '' })
    }
  }
  const sys = rep.system || {}
  const zero = sys['game functions that could not run and answered zero']
  if (zero && zero.length) out.push({ emitter: '(whole system)', severity: 1, title: 'Game functions answered zero: ' + zero.slice(0, 5).join(', '), why: 'Scripts called functions that only exist in the running game. Anything they drive (position, motion, colour) is zero, so those parts can look static or wrong.', where: 'Those emitters are marked in the report' })
  const bones = sys['bones or sockets the scripts read that are missing']
  if (bones && bones.length) out.push({ emitter: '(whole system)', severity: 1, title: 'Bones or sockets missing: ' + bones.slice(0, 5).join(', '), why: 'The effect is placed on a mesh that was not available, so its particles start at the origin.', where: 'Convert it as part of its Blueprint so the mesh is available' })
  const files = sys['files that could not be read']
  if (files && files.length) out.push({ emitter: '(whole system)', severity: 1, title: files.length + ' file(s) could not be read', why: 'Settings stored in them were skipped.', where: files.slice(0, 3).join(', ') })
  for (const f of readbackFindings(rep.readback)) out.push(f)
  out.sort((a, b) => a.severity - b.severity || String(a.emitter).localeCompare(String(b.emitter)))
  return out
}

function readbackLine(rb) {
  if (rb && rb.state === 'ok') return 'Unity readback: Unity played the built prefab and ' + rb.agree + ' of ' + rb.checked + ' measurements (particles alive, spread, size) agree with Unreal' + (rb.notInUnity.length ? '. Not measured in Unity: ' + rb.notInUnity.join(', ') : '') + '.'
  if (rb && rb.state === 'stale') return 'Unity readback: the saved Unity measurements are from an earlier conversion, so they are not used.'
  if (rb && rb.state === 'empty') return 'Unity readback: the saved Unity measurements had no usable lines, so only the converter\'s plan was compared.'
  return 'Unity readback: none. Unity was not run for this conversion, so only the converter\'s plan was compared.'
}

function describe(rep) {
  const list = findings(rep)
  const lines = ['PARTICLE DIAGNOSIS', '==================', 'asset: ' + rep.asset, 'overall: ' + rep.verdict]
  if (!list.length) {
    lines.push('', rep.verdict === 'MATCHES' ? (rep.readback && rep.readback.state === 'ok' ? 'Nothing found. The plan for Unity matches every value measured in Unreal, and the built prefab agreed on every measurement Unity made. That still is not a look at the effect itself.' : 'Nothing found. The plan for Unity matches every value measured in Unreal. The built prefab was not read back, so this does not prove it looks right.') : 'No rule applies to this report. The report itself may still list approximations.')
  } else {
    lines.push('', list.length + ' thing' + (list.length === 1 ? '' : 's') + ' to look at, most serious first:')
    list.forEach((f, i) => {
      lines.push('', (i + 1) + '. [' + f.emitter + '] ' + f.title)
      if (f.why) lines.push('   why it matters: ' + f.why)
      if (f.where) lines.push('   look at: ' + f.where)
    })
  }
  lines.push('', readbackLine(rep.readback))
  lines.push('', 'This is a rule-based check, so it only explains problems it has a rule for. The report holds the measured values.')
  return { text: lines.join('\n') + '\n', findings: list }
}

// A short question about the report, answered from it ("why is Sparks static", "colour", "what is wrong")
const WORDS = {
  motion: /\b(static|still|frozen|stuck|motion|moving|moves?|drift\w*|fall\w*|fly\w*|speed\w*)\b|not moving|doesn.?t move|no motion/,
  hidden: /\b(invisible|missing|nothing|disappear\w*|vanish\w*|hidden|gone)\b|can.?t (i )?see|not (drawn|showing|there)/,
  colour: /\b(colou?rs?|bright\w*|dim\w*|dark\w*|washed|glow\w*|faded?)\b/,
  life: /\b(life\w*|dies|die|dying|ends?|ending|long|short|loop\w*|repeats?|repeating)\b/,
  count: /\b(count|few|sparse|many|dense|rate|bursts?|spawn\w*|amount|thin|crowded)\b/,
  size: /\b(size|big|bigger|small|smaller|large|tiny|huge|scale)\b/,
  spin: /\b(spin\w*|rotat\w*|turn\w*|tumbl\w*|twist\w*|flap\w*)\b/,
  space: /\b(space|world|local|follows?|following|attached|parent)\b/,
  all: /\b(wrong|problems?|issues?|broken|bad|differ\w*|everything|summary|overall|fix|off)\b/
}
const TOPIC_ROWS = {
  motion: ['starting speed', 'distance travelled', 'per-particle motion', 'turn over', 'mesh spin'],
  hidden: ['renderers drawn', 'start size', 'brightest colour', 'particle lifetime'],
  colour: ['brightest colour'],
  life: ['particle lifetime', 'loop length'],
  count: ['spawn rate', 'burst particles', 'most particles alive'],
  size: ['start size'],
  spin: ['starting rotation', 'turn over', 'mesh spin'],
  space: ['simulation space']
}
const TOPIC_NAMES = { motion: 'movement', hidden: 'what is drawn', colour: 'colour', life: 'lifetime', count: 'particle count', size: 'size', spin: 'rotation', space: 'simulation space' }
const HELP = 'I can answer about what is wrong, movement (static), what is drawn, colour, lifetime, count, size, rotation and simulation space. Add an emitter name to ask about just that one.'

// ---- Ask: a small conversation about one report. It remembers what was being talked about, forgives typos and answers
// in sentences. Still fixed rules over the saved numbers, not an AI model

// Letters changed, added, dropped or swapped to turn one word into the other
function distance(a, b) {
  const d = Array.from({ length: a.length + 1 }, (_, i) => [i].concat(Array(b.length).fill(0)))
  for (let j = 0; j <= b.length; j++) d[0][j] = j
  for (let i = 1; i <= a.length; i++) for (let j = 1; j <= b.length; j++) {
    d[i][j] = Math.min(d[i - 1][j] + 1, d[i][j - 1] + 1, d[i - 1][j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1))
    if (i > 1 && j > 1 && a[i - 1] === b[j - 2] && a[i - 2] === b[j - 1]) d[i][j] = Math.min(d[i][j], d[i - 2][j - 2] + 1)
  }
  return d[a.length][b.length]
}

const TYPO_WORDS = ['static', 'moving', 'movement', 'speed', 'invisible', 'missing', 'colour', 'color', 'bright', 'lifetime', 'looping', 'count', 'spawn', 'burst', 'size', 'bigger', 'smaller', 'rotation', 'spinning', 'simulation', 'wrong', 'first', 'emitters']
function mend(q) {
  return q.replace(/[a-z]{6,}/g, w => {
    if (TYPO_WORDS.includes(w)) return w
    const near = TYPO_WORDS.find(t => t.length > 5 && distance(w, t) <= 1)
    return near || w
  })
}

function emittersNamed(rep, q) {
  const list = rep.emitters || []
  const plain = ' ' + q.replace(/[^a-z0-9]+/g, ' ').trim() + ' '
  const exact = list.filter(e => {
    const n = String(e.name).toLowerCase()
    // "wing" finds the emitter "Wings"; names shorter than 4 letters must match whole
    return n.length < 4 ? plain.includes(' ' + n + ' ') : q.includes(n) || (n.length > 4 && n.endsWith('s') && q.includes(n.slice(0, -1)))
  })
  if (exact.length) return exact
  const words = q.split(/[^a-z0-9_]+/).filter(w => w.length > 4 && !TYPO_WORDS.includes(w))
  return list.filter(e => words.some(w => distance(w, String(e.name).toLowerCase()) <= (w.length > 7 ? 2 : 1)))
}

const INTENT = {
  hello: /^(hi|hey|hello|yo|sup)\b[\s!.?]*$/,
  thanks: /^(thanks|thank you|thx|ty|cool|ok|okay|nice|great)\b[\s!.?]*$/,
  did: /what (did|has).*(fix|chang)|fix ?log|(did|has) (the )?fix|what changed|did it work/,
  how: /how (do|can|would|should) (i|you|we)|how to|fix (it|that|this|them)\b|can (you|it|this) (be )?fix|make it (match|right)/,
  why: /^(but |and |so )?why\b[^a-z]*(is (that|it|this))?[\s?.!]*$/,
  first: /\b(first|worst|biggest|most important|priority|start with)\b/,
  list: /\b(list|which|what|how many) (are )?(the )?(emitters|parts)\b|\bwhich (one|part|emitter)s? (is|are) (wrong|bad|off|broken)/,
  good: /\b(is (it|this) (good|ok|okay|right|accurate|fine)|does (it|this) match|how (good|close|accurate))\b/,
  more: /^(more|and|what else|anything else|keep going|go on|next)\b[\s?.!]*$/
}
const names = list => list.length < 2 ? list.join('') : list.slice(0, -1).join(', ') + ' and ' + list[list.length - 1]
const sentence = t => { const x = String(t || '').trim(); return x && !/[.!?]$/.test(x) ? x + '.' : x }

function one(f, n) {
  return (n ? n + '. ' : '') + f.emitter + ': ' + sentence(f.title) + (f.why ? ' ' + sentence(f.why) : '')
}

function howTo(f) {
  if (/^Not fixable/.test(f.where)) return f.emitter + ': this one cannot be fixed in the prefab. The converter needs to support it.'
  const place = String(f.where).replace(/^Unity Particle System > /, 'the ')
  const button = f.readback || /particle lifetime|spawn|burst|alive|start size|speed|travelled|loop length|simulation space/i.test(f.title)
  return f.emitter + ': ' + sentence(f.title) + ' Look at ' + (/^the /.test(place) ? place + ' settings on that system' : place.charAt(0).toLowerCase() + place.slice(1)) + '.' + (button ? ' The Fix button can try this one for you.' : ' The Fix button does not change this.')
}

function topicAnswer(rep, scope, topics) {
  const keys = []
  topics.forEach(t => TOPIC_ROWS[t].forEach(k => { if (!keys.includes(k)) keys.push(k) }))
  const lines = [], fine = [], none = []
  for (const e of scope) {
    if (e.verdict === 'NOT CONVERTED') { lines.push(e.name + ' is not in the Unity prefab at all.'); continue }
    const rows = (e.compare || []).filter(r => keys.some(k => String(r.what).toLowerCase().startsWith(k)))
    const bad = rows.filter(r => r.status === 'differs' || r.status === 'approx')
    if (!rows.length) { none.push(e.name); continue }
    if (!bad.length) { fine.push(e.name); continue }
    for (const r of bad) lines.push(e.name + ': ' + r.what + ' is ' + (r.unity === '-' ? 'nothing' : r.unity) + ' in Unity and ' + r.unreal + ' in Unreal. ' + sentence(r.why))
  }
  const about = names(topics.map(t => TOPIC_NAMES[t]))
  if (!lines.length && fine.length) lines.push('I see no difference in ' + about + ' for ' + names(fine) + '. That compares numbers only, so trust your eyes if it still looks off.')
  else if (fine.length) lines.push('The plan matches Unreal for ' + names(fine) + '.')
  if (none.length) lines.push('The report has no measurement of ' + about + ' for ' + names(none) + '.')
  return lines.join('\n')
}

// Returns the answer and what to remember for the next question
function converse(rep, question, memory, fixLog) {
  const q = mend(String(question || '').toLowerCase().trim())
  const past = memory || {}
  const named = emittersNamed(rep, q)
  let topics = Object.keys(TOPIC_ROWS).filter(k => WORDS[k].test(q))
  const keep = { emitters: past.emitters || [], topics: past.topics || [], shown: past.shown || 0 }
  const say = (text, change) => ({ text, memory: Object.assign(keep, change) })
  if (INTENT.hello.test(q)) return say('Hey. Ask me what is wrong with this effect, why a part looks a certain way, or how to fix it.')
  if (INTENT.thanks.test(q)) return say('No problem.')

  // A question naming no part is still about the one just discussed: "why is it static", "how do I fix that"
  const followsUp = /\b(it|its|that|this one|them|they)\b/.test(q) || INTENT.why.test(q) || INTENT.how.test(q) || /^(and|what about|how about)\b/.test(q)
  const scopeNames = named.length ? named.map(e => e.name) : followsUp ? keep.emitters : []
  if (!topics.length && (INTENT.why.test(q) || (named.length && /^(and|what about|how about)\b/.test(q)))) topics = keep.topics
  const all = findings(rep)
  const mine = all.filter(f => !scopeNames.length || scopeNames.includes(f.emitter))
  const scope = (rep.emitters || []).filter(e => !scopeNames.length || scopeNames.includes(e.name))
  const about = { emitters: scopeNames, topics }

  if (INTENT.did.test(q)) {
    if (!fixLog) return say('The Fix button has not been run on this conversion yet. Press it, then ask me again.')
    const body = fixLog.split('NEEDS A CONVERTER')[0].trim().split(/\r?\n/)
    const wanted = scopeNames.length ? body.filter(l => !/^[^:]+: /.test(l) || scopeNames.some(n => l.startsWith(n + ':'))) : body
    return say(wanted.join('\n'), about)
  }
  if (INTENT.how.test(q)) {
    const list = topics.length ? mine.filter(f => topics.some(t => TOPIC_ROWS[t].some(k => String(f.title).toLowerCase().includes(k)))) : mine
    const use = list.length ? list : mine
    if (!use.length) return say('I have nothing to fix' + (scopeNames.length ? ' on ' + names(scopeNames) : '') + ': the saved numbers match Unreal.', about)
    return say(use.slice(0, 3).map(howTo).join('\n'), { emitters: scopeNames.length ? scopeNames : [use[0].emitter], topics })
  }
  if (INTENT.first.test(q)) {
    if (!mine.length) return say('Nothing stands out. The saved numbers match Unreal.')
    return say('Start here. ' + howTo(mine[0]), { emitters: [mine[0].emitter], topics: [] })
  }
  if (INTENT.list.test(q)) {
    const list = (rep.emitters || []).map(e => e.name + ' (' + String(e.verdict).toLowerCase() + ')')
    return say('This effect has ' + list.length + ' part' + (list.length === 1 ? '' : 's') + ': ' + names(list) + '.')
  }
  if (INTENT.good.test(q)) {
    const ok = scope.filter(e => e.verdict === 'MATCHES').length
    if (scope.length === 1) return say(scope[0].name + (ok ? ' matches on every value I have. ' : ' does not match yet: ' + mine.length + ' thing' + (mine.length === 1 ? ' differs' : 's differ') + '. ') + readbackLine(rep.readback), about)
    return say(ok + ' of ' + scope.length + ' part' + (scope.length === 1 ? '' : 's') + ' match' + (ok === 1 ? 'es' : '') + ' on every value I have, and ' + mine.length + ' thing' + (mine.length === 1 ? ' differs' : 's differ') + '. ' + readbackLine(rep.readback), about)
  }
  if (INTENT.more.test(q) && keep.shown) {
    const list = all.filter(f => !keep.emitters.length || keep.emitters.includes(f.emitter))
    if (keep.shown >= list.length) return say('That was everything.', { shown: 0 })
    return say(list.slice(keep.shown, keep.shown + 4).map((f, i) => one(f, keep.shown + i + 1)).join('\n'), { shown: keep.shown + 4 })
  }
  if (topics.length) return say(topicAnswer(rep, scope, topics), Object.assign({ shown: 0 }, about))
  if (named.length || followsUp || WORDS.all.test(q)) {
    if (!mine.length) return say(scopeNames.length ? names(scopeNames) + ': I found nothing that differs from Unreal.' : 'I found nothing that differs from what was measured in Unreal.', about)
    const rest = mine.length - 4
    return say(mine.slice(0, 4).map((f, i) => one(f, i + 1)).join('\n') + (rest > 0 ? '\n' + rest + ' more. Say "more" to see them.' : ''), Object.assign({ shown: 4 }, about))
  }
  return say('I did not get that. Try "what should I fix first", "why is it static", "how do I fix it", "what did the fix change", or name a part: ' + names((rep.emitters || []).slice(0, 6).map(e => e.name)) + '.')
}

function ask(rep, question) {
  return converse(rep, question, null, '').text
}

// Values the report knows exactly, for the Fix button to set without searching
function fixSettings(rep) {
  const out = []
  for (const e of rep.emitters || []) {
    for (const r of e.compare || []) {
      if (r.status !== 'differs') continue
      if (r.what === 'simulation space') out.push(['SET', e.name, 'simulation space', r.unreal].join('|'))
      else if (r.what === 'loop length (s)' && Number(r.unreal) > 0) out.push(['SET', e.name, 'loop length', Number(r.unreal)].join('|'))
    }
  }
  return out
}

function load(dir) {
  const files = []
  const walk = (d, depth) => {
    let entries = []
    try { entries = fs.readdirSync(d, { withFileTypes: true }) } catch (e) { return }
    for (const x of entries) {
      const full = path.join(d, x.name)
      if (x.isFile() && /\.particlereport\.json$/i.test(x.name)) files.push(full)
      else if (x.isDirectory() && depth < 1) walk(full, depth + 1)
    }
  }
  walk(dir, 0)
  if (!files.length) return null
  files.sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs)
  const report = JSON.parse(fs.readFileSync(files[0], 'utf8'))
  try { report.readback = readback(path.dirname(files[0]), files[0]) } catch (e) { report.readback = { state: 'none' } }
  return { file: files[0], report }
}

function run(dir, question, notBefore, memory) {
  const got = load(dir)
  if (!got) return { ok: false, error: 'No particle report in this folder. Convert the particle again to make one.' }
  // The conversion that just finished must have written this report; an older one would show an old diagnosis as new
  if (notBefore && fs.statSync(got.file).mtimeMs < notBefore - 2000) return { ok: false, error: 'This conversion did not write a new report, so the old one is not shown. Check the log for why.' }
  const d = describe(got.report)
  const file = got.file.replace(/\.particlereport\.json$/i, '.particlediagnosis.txt')
  fs.writeFileSync(file, d.text)
  let fixLog = ''
  const logFile = got.file.replace(/\.particlereport\.json$/i, '.fixlog.txt')
  try { if (fs.statSync(logFile).mtimeMs >= fs.statSync(got.file).mtimeMs - 2000) fixLog = fs.readFileSync(logFile, 'utf8') } catch (e) {}
  const said = question ? require('./helper-brain').converse(got.report, question, memory, fixLog, { dir: path.dirname(got.file), stamp: fs.statSync(got.file).mtimeMs }) : null
  return {
    ok: true, file, text: d.text, count: d.findings.length, answer: said ? said.text : '', memory: said ? said.memory : null,
    reportFile: got.file.replace(/\.json$/i, '.txt'), report: got.report, findings: d.findings, modified: fs.statSync(got.file).mtimeMs
  }
}

// Every converted particle folder under the Particle Conversions folder that holds a report, newest first
function list(root) {
  const out = []
  let dirs = []
  try { dirs = fs.readdirSync(root, { withFileTypes: true }).filter(x => x.isDirectory()) } catch (e) { return out }
  for (const d of dirs) {
    const dir = path.join(root, d.name)
    let got = null
    try { got = load(dir) } catch (e) { continue }
    if (!got) continue
    const rep = got.report
    out.push({ name: d.name, dir, asset: rep.asset || '', verdict: rep.verdict || '', counts: rep.counts || {}, emitters: (rep.emitters || []).length, modified: fs.statSync(got.file).mtimeMs })
  }
  out.sort((a, b) => b.modified - a.modified)
  return out
}

module.exports = { run, describe, findings, ask, converse, fixSettings, load, list, parseCompare, unrealCompare, readback }
