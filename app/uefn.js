// Scans a folder of loose, uncooked Unreal files (a UEFN export): sorts every package into shaders, particles, meshes,
// sounds and textures, and lists what each one refers to that is not in the folder. It reads only the start of each
// file (the name table), so it does not depend on the package's save version.
const fs = require('fs')
const path = require('path')

const HEAD = 256 * 1024
const PACKAGE_EXT = /\.(uasset|umap)$/i

const CATEGORIES = ['shader', 'particle', 'mesh', 'sound', 'texture', 'other']

// File-name prefix -> [class, category]. Checked first, because the name table also lists every class the file refers to.
const PREFIX = [
  ['ns_', 'NiagaraSystem', 'particle'], ['ne_', 'NiagaraEmitter', 'particle'], ['ps_', 'ParticleSystem', 'particle'],
  ['mi_', 'MaterialInstanceConstant', 'shader'], ['mf_', 'MaterialFunction', 'shader'], ['mpc_', 'MaterialParameterCollection', 'shader'], ['m_', 'Material', 'shader'],
  ['sm_', 'StaticMesh', 'mesh'], ['skm_', 'SkeletalMesh', 'mesh'], ['sk_', 'SkeletalMesh', 'mesh'],
  ['sw_', 'SoundWave', 'sound'], ['sc_', 'SoundCue', 'sound'], ['a_', 'SoundWave', 'sound'],
  ['t_', 'Texture2D', 'texture'], ['bp_', 'Blueprint', 'other'], ['wbp_', 'Blueprint', 'other']
]

// Folder name (as in the user's UEFN export) -> [class, category]
const FOLDER = [
  ['niagara_effects', 'NiagaraSystem', 'particle'], ['niagara_scripts', 'NiagaraScript', 'particle'], ['niagara', 'NiagaraSystem', 'particle'], ['particles', 'NiagaraSystem', 'particle'],
  ['materialfunctions', 'MaterialFunction', 'shader'], ['materialparametercollection', 'MaterialParameterCollection', 'shader'], ['materials', 'Material', 'shader'],
  ['textures', 'Texture2D', 'texture'], ['sounds', 'SoundWave', 'sound'], ['audio', 'SoundWave', 'sound'], ['meshes', 'StaticMesh', 'mesh'], ['curves', 'Curve', 'other']
]

// Last resort: classes found in the name table, in the order they are believed to belong to the file itself.
const CLASS_TOKENS = [
  ['NiagaraSystem', 'particle'], ['NiagaraEmitter', 'particle'], ['ParticleSystem', 'particle'],
  ['SkeletalMesh', 'mesh'], ['StaticMesh', 'mesh'],
  ['SoundWave', 'sound'], ['SoundCue', 'sound'],
  ['MaterialInstanceConstant', 'shader'], ['MaterialParameterCollection', 'shader'], ['Material', 'shader'],
  ['Texture2D', 'texture'], ['TextureCube', 'texture'],
  ['CurveLinearColor', 'other'], ['CurveFloat', 'other'], ['Blueprint', 'other']
]

const ENGINE_ROOTS = /^\/(Engine|Niagara|Script|Paper2D|Water|Landscape|Interchange|NiagaraAnimNotifies|NiagaraFluids|Chaos|FortniteGame)(\/|$)/i
const NAME_TOKEN = /[A-Za-z0-9_.\/+\-]{3,}/g
const ASSET_PATH = /^\/[A-Za-z0-9_]+(\/[A-Za-z0-9_.\-]+)+$/

function slash(p) { return p.replace(/\\/g, '/') }

function readHead(file, size) {
  return new Promise((resolve, reject) => {
    fs.open(file, 'r', (err, fd) => {
      if (err) return reject(err)
      const n = Math.min(size, HEAD)
      const buf = Buffer.alloc(n)
      fs.read(fd, buf, 0, n, 0, (e, got) => {
        fs.close(fd, () => {})
        if (e) return reject(e)
        resolve(buf.slice(0, got))
      })
    })
  })
}

function listPackages(root) {
  const out = []
  const walk = dir => {
    let entries = []
    try { entries = fs.readdirSync(dir, { withFileTypes: true }) } catch (e) { return }
    for (const d of entries) {
      const full = path.join(dir, d.name)
      if (d.isDirectory()) walk(full)
      else if (PACKAGE_EXT.test(d.name)) {
        let size = 0
        try { size = fs.statSync(full).size } catch (e) {}
        out.push({ full, rel: slash(path.relative(root, full)), size })
      }
    }
  }
  walk(root)
  return out
}

function classify(name, rel, tokens) {
  const base = name.toLowerCase()
  for (const [pre, cls, cat] of PREFIX) if (base.startsWith(pre)) return { cls, cat, how: 'name' }
  const parts = slash(rel).toLowerCase().split('/')
  parts.pop()
  for (let i = parts.length - 1; i >= 0; i--) {
    const hit = FOLDER.find(f => f[0] === parts[i])
    if (hit) return { cls: hit[1], cat: hit[2], how: 'folder' }
  }
  for (const [cls, cat] of CLASS_TOKENS) if (tokens.has(cls)) return { cls, cat, how: 'contents' }
  return { cls: 'Unknown', cat: 'other', how: 'none' }
}

function tokensOf(buf) {
  const text = buf.toString('latin1')
  const set = new Set()
  const m = text.match(NAME_TOKEN)
  if (m) for (const t of m) set.add(t)
  return set
}

async function scan(folder, onProgress) {
  const root = path.resolve(folder)
  const folderName = path.basename(root)
  const files = listPackages(root)
  const byRel = new Map()
  for (const f of files) byRel.set(slash(f.rel).replace(PACKAGE_EXT, '').toLowerCase(), f)
  const folderSeg = '/' + folderName.toLowerCase() + '/'
  const roots = new Map()
  const items = []
  let redirectors = 0
  let done = 0
  const queue = files.slice()

  const worker = async () => {
    while (queue.length) {
      const f = queue.shift()
      let tokens = new Set()
      let failed = ''
      try { tokens = tokensOf(await readHead(f.full, f.size)) } catch (e) { failed = e.message }
      done++
      if (onProgress && done % 25 === 0) onProgress(done, files.length)
      const name = path.basename(f.rel).replace(PACKAGE_EXT, '')
      if (tokens.has('ObjectRedirector') && f.size < 4096) { redirectors++; continue }
      const c = classify(name, f.rel, tokens)
      const missing = { project: [], game: [], engine: [] }
      const self = slash(f.rel).replace(PACKAGE_EXT, '').toLowerCase()
      for (const t of tokens) {
        if (t[0] !== '/' || !ASSET_PATH.test(t) || t.startsWith('/Script/')) continue
        const pkg = t.replace(/\.[^\/.]+$/, '')
        const lower = pkg.toLowerCase()
        const at = lower.indexOf(folderSeg)
        if (at >= 0) {
          const first = pkg.slice(1, pkg.indexOf('/', 1))
          if (first && first.toLowerCase() !== folderName.toLowerCase()) roots.set(first, (roots.get(first) || 0) + 1)
          const rel = lower.slice(at + folderSeg.length)
          if (rel === self || byRel.has(rel)) continue
          missing.project.push(pkg)
        } else if (/^\/Game\//i.test(pkg)) missing.game.push(pkg)
        else if (ENGINE_ROOTS.test(pkg)) missing.engine.push(pkg)
        else missing.project.push(pkg)
      }
      items.push({
        name, rel: slash(f.rel), size: f.size, cat: c.cat, cls: c.cls, how: c.how, failed,
        missing: { project: missing.project.length, game: missing.game.length, engine: missing.engine.length },
        gaps: { project: missing.project.slice(0, 40), game: missing.game.slice(0, 40), engine: missing.engine.slice(0, 40) }
      })
    }
  }
  await Promise.all(Array.from({ length: 12 }, worker))
  items.sort((a, b) => a.rel.localeCompare(b.rel))
  const counts = {}
  for (const c of CATEGORIES) counts[c] = 0
  for (const it of items) counts[it.cat]++
  const rootList = Array.from(roots.entries()).sort((a, b) => b[1] - a[1]).map(e => e[0])
  return { folder: root, folderName, roots: rootList, counts, redirectors, total: items.length, items }
}

// What the scanned files refer to but the folder does not hold, as one list: each missing package once, with the files that need it.
function missingReport(result) {
  const kinds = [
    ['project', 'Not in your folder (project files)'],
    ['game', 'Fortnite game files (need your Fortnite install)'],
    ['engine', 'Unreal Engine files (ship with Unreal)']
  ]
  const unique = {}
  const lines = ['UEFN MISSING REFERENCES', '=======================', 'folder: ' + result.folder, result.total + ' packages scanned', '']
  const totals = {}
  for (const [key, title] of kinds) {
    const by = new Map()
    for (const it of result.items) for (const pkg of it.gaps[key]) {
      if (!by.has(pkg)) by.set(pkg, [])
      by.get(pkg).push(it.name)
    }
    unique[key] = by.size
    totals[key] = result.items.filter(it => it.missing[key] > 0).length
    lines.push(title + ': ' + by.size + ' missing, needed by ' + totals[key] + ' of your files')
    for (const [pkg, users] of Array.from(by.entries()).sort((a, b) => a[0].localeCompare(b[0]))) {
      lines.push('  ' + pkg + '   (needed by ' + users.slice(0, 3).join(', ') + (users.length > 3 ? ' and ' + (users.length - 3) + ' more' : '') + ')')
    }
    lines.push('')
  }
  lines.push('Each file lists at most its first 40 missing references of each kind.')
  return { text: lines.join('\n') + '\n', unique, totals }
}

// The path the converters and exporters are given for one scanned item.
function assetPath(result, item) {
  const rel = item.rel.replace(PACKAGE_EXT, '')
  return '/' + result.folderName + '/' + rel + '.' + item.name
}

module.exports = { scan, assetPath, missingReport, CATEGORIES }
