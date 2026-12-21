const fs = require('fs')
const path = require('path')
const diagnose = require('./diagnose')

const HELLO = /^(hi|hii+|hey|hello|yo|sup|howdy|good (morning|afternoon|evening))( there| again| helper| buddy)?( how are you| what'?s up)?[\s!.?,]*$/
const HELP = /^(help|menu|options)[\s?!.]*$|what (can|do) you (do|fix|help)|how can you help/
const LOG = /^log[\s!.?]*$|\b(make|write|create|save|send|give|need|export)\b.*\b(log|report)\b|log for claude/
const MORE = /^(more|what else|anything else|next|go on)\b[\s?.!]*$/
const GREETINGS = ['Hi, how can I help you?', 'Hey. Want me to go through what is off?', 'Hello. Which of these should we look at?', 'Hi again. Ready to check this effect.']

// Knowledge is one file beside the particle folders, so it carries over between effects and restarts
const storeFile = dir => path.join(path.dirname(dir), 'helper-knowledge.json')
function recall(dir) {
  try {
    const k = JSON.parse(fs.readFileSync(storeFile(dir), 'utf8'))
    return k && k.effects ? k : { effects: {}, hello: 0 }
  } catch (e) { return { effects: {}, hello: 0 } }
}
function remember(dir, k) {
  try { fs.writeFileSync(storeFile(dir), JSON.stringify(k)) } catch (e) {}
}

const kinds = found => [...new Set(found.map(f => String(f.title).split(':')[0]))]

function options(found) {
  if (!found.length) return 'I found no differences in the saved numbers. If it still looks wrong, say "make a log".'
  return 'I can look at: ' + kinds(found).slice(0, 5).join(', ') + '.\nSay "what should I fix first", "how do I fix it" or "make a log".'
}

// What earlier checks say about this effect and about the same problem elsewhere
function history(k, asset, found) {
  const lines = []
  const past = k.effects[asset]
  if (past && past.before !== undefined && past.before !== found.length) lines.push('Last conversion of this effect had ' + past.before + ' difference(s), this one has ' + found.length + '.')
  for (const kind of kinds(found)) {
    const others = Object.keys(k.effects).filter(a => a !== asset && k.effects[a].kinds.includes(kind))
    if (others.length) lines.push('"' + kind + '" also showed up in ' + others.slice(0, 3).join(', ') + ', so it may be a converter bug.')
  }
  return lines.slice(0, 3).join('\n')
}

function writeLog(dir, rep, found, fixLog, question, k) {
  const out = ['FORTNITE UNITY CONVERTER - PARTICLE PROBLEM LOG', 'Asset: ' + rep.asset, 'Date: ' + new Date().toISOString(), '']
  out.push('DIFFERENCES (' + found.length + ')')
  for (const e of rep.emitters || []) {
    if (e.verdict === 'NOT CONVERTED') out.push(e.name + ' | not converted')
    for (const r of e.compare || []) if (r.status === 'differs' || r.status === 'approx') out.push([e.name, r.what, 'Unreal=' + r.unreal, 'Unity=' + r.unity, r.status, r.why || ''].join(' | '))
  }
  out.push('', 'FIX BUTTON RESULT', fixLog || 'Not run', '', 'UNITY READBACK: ' + ((rep.readback && rep.readback.state) || 'none'), '', 'SEEN BEFORE', history(k, rep.asset, found) || 'No', '', 'LAST QUESTION: ' + (question || '-'))
  const name = String(rep.asset || 'effect').split(/[\\/.]/).filter(Boolean).pop().replace(/[^\w-]/g, '_')
  const file = path.join(dir, name + '.claude-log.txt')
  fs.writeFileSync(file, out.join('\n'))
  return file
}

function converse(rep, question, memory, fixLog, opts) {
  const q = String(question || '').toLowerCase().trim()
  const dir = opts && opts.dir
  const past = memory || {}
  const found = diagnose.findings(rep)
  const k = dir ? recall(dir) : { effects: {}, hello: 0 }
  const asset = rep.asset || 'effect'
  const old = k.effects[asset]
  // "before" is the count from the previous conversion, so asking twice does not overwrite it
  const same = old && old.stamp === (opts && opts.stamp)
  if (dir) k.effects[asset] = { stamp: opts.stamp, count: found.length, before: same ? old.before : old && old.count, kinds: kinds(found) }
  const say = text => ({ text, memory: Object.assign({ emitters: [], topics: [], shown: 0 }, past) })
  let said
  if (HELLO.test(q)) {
    said = say(GREETINGS[k.hello % GREETINGS.length] + '\n' + options(found))
    k.hello++
  } else if (HELP.test(q)) {
    said = say(options(found))
  } else if (LOG.test(q) && !/fix ?log/.test(q)) {
    if (!dir) said = say('Open a converted particle folder first.')
    else {
      try { said = say('Saved ' + writeLog(dir, rep, found, fixLog, past.last, k) + '. Send that file to Claude.') }
      catch (e) { said = say('I could not write the log: ' + e.message) }
    }
  } else if (MORE.test(q) && !past.shown) {
    said = say('Nothing more queued. ' + options(found))
  } else {
    said = diagnose.converse(rep, q, past, fixLog)
    if (said.text.startsWith('I did not get that')) said.text = 'I only handle this converter\'s particle effects, and I did not understand that one.\n' + options(found)
    else if (/what.*wrong|what should i fix|first/.test(q)) {
      const h = history(k, asset, found)
      if (h) said.text += '\n' + h
    }
    said.memory.last = q
  }
  if (dir) remember(dir, k)
  return said
}

module.exports = { converse }
