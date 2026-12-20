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
        why: (rule ? rule[1] + ' ' : '') + (r.why || ''),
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
    lines.push('', rep.verdict === 'MATCHES' ? 'Nothing found. Every value the report measures matches Unreal.' : 'No rule applies to this report. The report itself may still list approximations.')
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

// A short question about the report, answered from it ("why is Sparks static", "lifetime", "colour")
const TOPICS = [
  [/static|not moving|doesn.?t move|no motion|frozen|still/, ['starting speed', 'distance travelled', 'per-particle motion', 'turn over', 'mesh spin']],
  [/invisible|nothing|missing|not drawn|can.?t see|disappear/, ['renderers drawn', 'start size', 'brightest colour', 'particle lifetime']],
  [/colou?r|bright|dim|dark|washed/, ['brightest colour']],
  [/life|die|end|long|short/, ['particle lifetime', 'loop length']],
  [/count|few|sparse|many|dense|rate|burst|spawn/, ['spawn rate', 'burst particles', 'most particles alive']],
  [/size|big|small|large|tiny/, ['start size']],
  [/spin|rotat|turn|tumble/, ['starting rotation', 'turn over', 'mesh spin']],
  [/space|world|local|follow/, ['simulation space']]
]
function ask(rep, question) {
  const q = String(question || '').toLowerCase()
  const named = (rep.emitters || []).filter(e => q.includes(String(e.name).toLowerCase()))
  const scope = named.length ? named : rep.emitters || []
  const topic = TOPICS.find(t => t[0].test(q))
  if (!topic) return 'I can answer about motion (static), invisible emitters, colour, lifetime, count, size, rotation and simulation space. Name an emitter to ask about just that one.'
  const lines = []
  for (const e of scope) {
    const rows = (e.compare || []).filter(r => topic[1].some(k => r.what.toLowerCase().startsWith(k)))
    const bad = rows.filter(r => r.status === 'differs' || r.status === 'approx')
    if (!rows.length) { lines.push(e.name + ': the report has no measurement for this (' + e.verdict + ')'); continue }
    if (!bad.length) { lines.push(e.name + ': the measured values match (' + rows.map(r => r.what + ' ' + r.unity).join('; ') + ')'); continue }
    for (const r of bad) lines.push(e.name + ': ' + r.what + ': Unreal ' + r.unreal + ', Unity ' + r.unity + '. ' + r.why)
  }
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

function run(dir, question) {
  const got = load(dir)
  if (!got) return { ok: false, error: 'No particle report in this folder. Convert the particle again to make one.' }
  const d = describe(got.report)
  const file = got.file.replace(/\.particlereport\.json$/i, '.particlediagnosis.txt')
  fs.writeFileSync(file, d.text)
  return { ok: true, file, text: d.text, count: d.findings.length, answer: question ? ask(got.report, question) : '' }
}

module.exports = { run, describe, findings, ask, load }
