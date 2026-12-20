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
  out.sort((a, b) => a.severity - b.severity || String(a.emitter).localeCompare(String(b.emitter)))
  return out
}

function describe(rep) {
  const list = findings(rep)
  const lines = ['PARTICLE DIAGNOSIS', '==================', 'asset: ' + rep.asset, 'overall: ' + rep.verdict]
  if (!list.length) {
    lines.push('', rep.verdict === 'MATCHES' ? 'Nothing found. The plan for Unity matches every value measured in Unreal. The built prefab was not read back, so this does not prove it looks right.' : 'No rule applies to this report. The report itself may still list approximations.')
  } else {
    lines.push('', list.length + ' thing' + (list.length === 1 ? '' : 's') + ' to look at, most serious first:')
    list.forEach((f, i) => {
      lines.push('', (i + 1) + '. [' + f.emitter + '] ' + f.title)
      if (f.why) lines.push('   why it matters: ' + f.why)
      if (f.where) lines.push('   look at: ' + f.where)
    })
  }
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

function emittersNamed(rep, q) {
  // "wing" finds the emitter "Wings"; names shorter than 4 letters must match whole
  return (rep.emitters || []).filter(e => {
    const n = String(e.name).toLowerCase()
    return q.includes(n) || (n.length > 4 && n.endsWith('s') && q.includes(n.slice(0, -1)))
  })
}

function findingLines(list, max) {
  const lines = list.slice(0, max).map((f, i) => (i + 1) + '. [' + f.emitter + '] ' + f.title + (f.where ? ' (look at: ' + f.where + ')' : ''))
  if (list.length > max) lines.push('+ ' + (list.length - max) + ' more in the full diagnosis')
  return lines
}

function ask(rep, question) {
  const q = String(question || '').toLowerCase()
  const named = emittersNamed(rep, q)
  const scope = named.length ? named : rep.emitters || []
  const topics = Object.keys(TOPIC_ROWS).filter(k => WORDS[k].test(q))
  if (!topics.length) {
    if (!named.length && !WORDS.all.test(q)) return HELP
    const list = findings(rep).filter(f => !named.length || named.some(e => e.name === f.emitter))
    if (!list.length) return named.length ? named.map(e => e.name + ': nothing found that differs from Unreal (' + e.verdict + ')').join('\n') : 'Nothing found that differs from the plan measured in Unreal.'
    return findingLines(list, 6).join('\n')
  }
  const keys = []
  topics.forEach(t => TOPIC_ROWS[t].forEach(k => { if (!keys.includes(k)) keys.push(k) }))
  const lines = ['About ' + topics.map(t => TOPIC_NAMES[t]).join(' and ') + ':']
  const fine = [], none = []
  for (const e of scope) {
    if (e.verdict === 'NOT CONVERTED') { lines.push('  ' + e.name + ': not in the Unity prefab'); continue }
    const rows = (e.compare || []).filter(r => keys.some(k => String(r.what).toLowerCase().startsWith(k)))
    const bad = rows.filter(r => r.status === 'differs' || r.status === 'approx')
    if (!rows.length) { none.push(e.name); continue }
    if (!bad.length) { fine.push(e.name + ' (' + rows.map(r => r.what + ' ' + r.unity).join('; ') + ')'); continue }
    for (const r of bad) lines.push('  ' + e.name + ': ' + r.what + ': Unreal ' + r.unreal + ', Unity ' + r.unity + '. ' + (r.why || ''))
  }
  // Emitters that agree are listed once instead of one line each
  if (fine.length) lines.push('  Plan matches Unreal: ' + fine.join(', '))
  if (none.length) lines.push('  The report has no measurement for this on: ' + none.join(', '))
  return lines.join('\n')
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
  return { file: files[0], report: JSON.parse(fs.readFileSync(files[0], 'utf8')) }
}

function run(dir, question, notBefore) {
  const got = load(dir)
  if (!got) return { ok: false, error: 'No particle report in this folder. Convert the particle again to make one.' }
  // The conversion that just finished must have written this report; an older one would show an old diagnosis as new
  if (notBefore && fs.statSync(got.file).mtimeMs < notBefore - 2000) return { ok: false, error: 'This conversion did not write a new report, so the old one is not shown. Check the log for why.' }
  const d = describe(got.report)
  const file = got.file.replace(/\.particlereport\.json$/i, '.particlediagnosis.txt')
  fs.writeFileSync(file, d.text)
  return {
    ok: true, file, text: d.text, count: d.findings.length, answer: question ? ask(got.report, question) : '',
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

module.exports = { run, describe, findings, ask, load, list }
