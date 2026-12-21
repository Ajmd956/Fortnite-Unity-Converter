// Scans a folder of loose, uncooked Unreal files (a UEFN export): sorts every package into shaders, particles, meshes,
// sounds and textures, and lists what each one refers to that is not in the folder. It reads only the start of each
// file. The name table is found by its own structure (a count and an offset followed by that many valid names), so it
// does not depend on the package's save version. A file whose name table cannot be found is read the older way, as
// plain text over the start of the file, and is counted in the report.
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
  ['SoundCue', 'sound'], ['SoundWave', 'sound'],
  ['MaterialInstanceConstant', 'shader'], ['MaterialParameterCollection', 'shader'], ['Material', 'shader'],
  ['Texture2D', 'texture'], ['TextureCube', 'texture'],
  ['CurveLinearColor', 'other'], ['CurveFloat', 'other'], ['Blueprint', 'other']
]

// Content that ships with Fortnite itself (Niagara effect types, base materials and so on), not part of a UEFN project
const FORTNITE_PLUGIN_ROOTS = /^\/(NiagaraValkyrie|FortniteBaseMaterials|InterchangeAssets|EpicBaseTextures|SidewaysGameplay|Figment_S\d+)(\/|$)/i
// Files the editor writes for itself, which a copy of the folder does not need
const EDITOR_GENERATED = /\/__External(Actors|Objects)__\//i
// References that never become an exported file: effect types, HLOD layers, string tables, physical materials, light and toy components, glTF defaults.
// A converter has nothing to load from them, so they are listed apart and never counted as missing.
const NO_OUTPUT = /\/(EffectTypes|FXTypes|HLODSetup|Localization|FortressPhysicalMaterials|LightSource)\/|\/(NET_|FXType_|UEFN_DefaultEffectType|StringTable_|DefaultHLODLayer|ToyOptionsComponent|BR_Pointlight_Component)|^\/InterchangeAssets\//i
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
  const dirs = new Set()
  const walk = dir => {
    let entries = []
    try { entries = fs.readdirSync(dir, { withFileTypes: true }) } catch (e) { return }
    for (const d of entries) {
      const full = path.join(dir, d.name)
      if (d.isDirectory()) {
        dirs.add(slash(path.relative(root, full)).toLowerCase())
        walk(full)
      } else if (PACKAGE_EXT.test(d.name)) {
        let size = 0
        try { size = fs.statSync(full).size } catch (e) {}
        out.push({ full, rel: slash(path.relative(root, full)), size })
      }
    }
  }
  walk(root)
  return { files: out, dirs }
}

function parseNames(buf, offset, count) {
  const out = []
  let p = offset
  for (let n = 0; n < count; n++) {
    if (p + 4 > buf.length) return out.length >= 8 ? out : null
    const len = buf.readInt32LE(p)
    p += 4
    if (len === 0 || len > 2048 || len < -2048) return null
    let name
    if (len > 0) {
      if (p + len + 4 > buf.length) return out.length >= 8 ? out : null
      if (buf[p + len - 1] !== 0) return null
      for (let k = 0; k < len - 1; k++) if (buf[p + k] < 0x20 || buf[p + k] > 0x7e) return null
      name = buf.toString('latin1', p, p + len - 1)
      p += len
    } else {
      const bytes = -len * 2
      if (p + bytes + 4 > buf.length) return out.length >= 8 ? out : null
      if (buf.readUInt16LE(p + bytes - 2) !== 0) return null
      name = buf.toString('utf16le', p, p + bytes - 2)
      p += bytes
    }
    p += 4
    out.push(name)
  }
  return out
}

function readNameTable(buf) {
  const limit = Math.min(buf.length - 8, 8192)
  for (let i = 0; i < limit; i++) {
    const count = buf.readInt32LE(i)
    const offset = buf.readInt32LE(i + 4)
    if (count < 8 || count > 400000 || offset < i + 8 || offset >= buf.length - 8) continue
    const names = parseNames(buf, offset, count)
    if (names) return names
  }
  return null
}

function isRepeatedMount(parts) {
  return parts.length >= 3 && parts[0].toLowerCase() === parts[1].toLowerCase()
}

function findUnderOtherRoot(parts, byRel, dirs) {
  const first = isRepeatedMount(parts) ? 2 : 1
  for (let k = first; k < parts.length; k++) {
    const tail = parts.slice(k)
    if (tail.length < 2 && !(isRepeatedMount(parts) && k === 2)) break
    const rel = tail.join('/').toLowerCase()
    if (byRel.has(rel) || dirs.has(rel)) return k
  }
  return -1
}

const SHORT_CLASSES = /^(Blueprint|WidgetBlueprint|AnimBlueprint|ControlRigBlueprint|NiagaraSystem|NiagaraEmitter|NiagaraScript|ParticleSystem|StaticMesh|SkeletalMesh|SoundWave|SoundCue|SoundAttenuation|SoundClass|SoundMix|SoundSubmix|SoundConcurrency|MetaSoundSource|Material|MaterialInstanceConstant|MaterialFunction\w*|MaterialParameterCollection|Texture2D|TextureCube|Texture2DArray|VolumeTexture|TextureRenderTarget2D|AnimSequence|AnimMontage|BlendSpace|PoseAsset|Skeleton|PhysicsAsset|CurveFloat|CurveLinearColor|CurveVector|DataTable|DataAsset|World|UserDefinedEnum|UserDefinedStruct)$/

// What the file says it is: the asset list in its header holds the asset's name followed by its class path.
// Returns the class name ("Blueprint", "NiagaraSystem"...) or null when the header has no such entry.
function ownClass(buf, name) {
  const text = buf.toString('latin1').toLowerCase()
  const want = name.toLowerCase() + '\0'
  for (let i = text.indexOf(want, 4); i >= 0; i = text.indexOf(want, i + 1)) {
    if (buf.readInt32LE(i - 4) !== want.length) continue
    const p = i + want.length
    if (p + 4 > buf.length) break
    const len = buf.readInt32LE(p)
    if (len < 4 || len > 256 || p + 4 + len > buf.length) continue
    const value = buf.toString('latin1', p + 4, p + 3 + len)
    const m = value.match(/^\/Script\/\w+\.(\w+)$/)
    if (m) return m[1]
    // Files saved by older Unreal versions write the short class name. Only known ones count: other strings can follow a name too
    if (SHORT_CLASSES.test(value)) return value
  }
  return null
}

function categoryOf(cls) {
  if (/^(NiagaraSystem|NiagaraEmitter|NiagaraScript|ParticleSystem)$/.test(cls)) return 'particle'
  if (/^(StaticMesh|SkeletalMesh)$/.test(cls)) return 'mesh'
  if (/^(SoundWave|SoundCue)$/.test(cls)) return 'sound'
  if (/^(Material|MaterialInstanceConstant|MaterialFunction\w*|MaterialParameterCollection)$/.test(cls)) return 'shader'
  if (/^(Texture2D|TextureCube|Texture2DArray|VolumeTexture)$/.test(cls)) return 'texture'
  return 'other'
}

function classify(name, rel, tokens, own) {
  if (own) return { cls: own, cat: categoryOf(own), how: 'class' }
  // No entry to read, so guess. A Blueprint, particle or mesh refers to sounds and materials, never the other way round
  const prefixed = PREFIX.find(x => name.toLowerCase().startsWith(x[0]))
  if (!prefixed) {
    for (const cls of ['WidgetBlueprint', 'AnimBlueprint', 'Blueprint', 'BlueprintGeneratedClass']) if (tokens.has(cls)) return { cls: cls === 'BlueprintGeneratedClass' ? 'Blueprint' : cls, cat: 'other', how: 'contents' }
    for (const cls of ['NiagaraSystem', 'NiagaraEmitter', 'ParticleSystem', 'SkeletalMesh', 'StaticMesh']) if (tokens.has(cls)) return { cls, cat: categoryOf(cls), how: 'contents' }
  }
  const base = name.toLowerCase()
  for (const [pre, cls, cat] of PREFIX) if (base.startsWith(pre)) return { cls, cat, how: 'name' }
  // Attenuation settings ("..._Att") only say how a sound fades with distance. They hold no audio
  if (/_att(enuation)?$/.test(base)) return { cls: 'SoundAttenuation', cat: 'other', how: 'name' }
  // A cue has no audio of its own, so it belongs in the Sound Cue viewer, not the wave player. UEFN names one "<Sound>_Cue", but a
  // new cue keeps the editor's default name ("NewSoundCue"), and people type "New Cue" too
  if (/(^|[_\s-])cue$|soundcue$/.test(base) || tokens.has('SoundNodeWavePlayer')) return { cls: 'SoundCue', cat: 'sound', how: 'name' }
  // An empty cue has no wave-player node and may sit in an Audio or Sounds folder, so its own class beats the folder it is in.
  // A wave's name table never lists SoundCue, and a cue that plays waves is caught above
  if (tokens.has('SoundCue') && !tokens.has('SoundWave')) return { cls: 'SoundCue', cat: 'sound', how: 'contents' }
  const parts = slash(rel).toLowerCase().split('/')
  parts.pop()
  for (let i = parts.length - 1; i >= 0; i--) {
    const hit = FOLDER.find(f => f[0] === parts[i])
    if (hit) return { cls: hit[1], cat: hit[2], how: 'folder' }
  }
  for (const [cls, cat] of CLASS_TOKENS) if (tokens.has(cls)) return { cls, cat, how: 'contents' }
  return { cls: 'Unknown', cat: 'other', how: 'none' }
}

function packageVersion(buf) {
  if (!buf || buf.length < 20) return null
  const tag = buf.readUInt32LE(0)
  if (tag !== 0x9E2A83C1) return { error: 'not a package (first bytes 0x' + tag.toString(16) + ')' }
  let p = 4
  const legacy = buf.readInt32LE(p); p += 4
  if (legacy !== -4) p += 4
  if (p + 8 > buf.length) return null
  const ue4 = buf.readInt32LE(p); p += 4
  let ue5 = 0
  if (legacy <= -8) { ue5 = buf.readInt32LE(p); p += 4 }
  if (p + 4 > buf.length) return null
  const licensee = buf.readInt32LE(p)
  return { legacy, ue4, ue5, licensee }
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
  const listed = listPackages(root)
  const files = listed.files
  const dirs = listed.dirs
  const byRel = new Map()
  for (const f of files) byRel.set(slash(f.rel).replace(PACKAGE_EXT, '').toLowerCase(), f)
  const folderSeg = '/' + folderName.toLowerCase() + '/'
  const roots = new Map()
  const otherRoots = new Map()
  const items = []
  let redirectors = 0
  let nameTableFiles = 0
  let textReadFiles = 0
  let underOtherRoot = 0
  let version = null
  let done = 0
  const queue = files.slice()

  const worker = async () => {
    while (queue.length) {
      const f = queue.shift()
      let tokens = new Set()
      let failed = ''
      let viaNames = false
      let own = null
      const name = path.basename(f.rel).replace(PACKAGE_EXT, '')
      try {
        const head = await readHead(f.full, f.size)
        if (!version) version = Object.assign({ file: f.rel }, packageVersion(head) || { error: 'header too short' })
        const names = readNameTable(head)
        if (names) { tokens = new Set(names); viaNames = true } else tokens = tokensOf(head)
        own = ownClass(head, name)
        // a large header can put the asset list past the first block
        if (!own && f.size > head.length && f.size <= 32 * 1024 * 1024) own = ownClass(await fs.promises.readFile(f.full), name)
      } catch (e) { failed = e.message }
      if (viaNames) nameTableFiles++
      else if (!failed) textReadFiles++
      done++
      if (onProgress && done % 25 === 0) onProgress(done, files.length)
      if (tokens.has('ObjectRedirector') && f.size < 4096) { redirectors++; continue }
      const c = classify(name, f.rel, tokens, own)
      const missing = { project: [], game: [], engine: [], skipped: [] }
      const self = slash(f.rel).replace(PACKAGE_EXT, '').toLowerCase()
      for (const t of tokens) {
        if (t[0] !== '/' || !ASSET_PATH.test(t) || t.startsWith('/Script/') || EDITOR_GENERATED.test(t)) continue
        const pkg = t.replace(/\.[^\/.]+$/, '')
        const lower = pkg.toLowerCase()
        const at = lower.indexOf(folderSeg)
        if (at >= 0) {
          const first = pkg.slice(1, pkg.indexOf('/', 1))
          if (first && first.toLowerCase() !== folderName.toLowerCase()) roots.set(first, (roots.get(first) || 0) + 1)
          const rel = lower.slice(at + folderSeg.length)
          if (rel === self || byRel.has(rel) || dirs.has(rel)) continue
          missing.project.push(pkg)
        } else if (NO_OUTPUT.test(pkg) && (/^\/Game\//i.test(pkg) || FORTNITE_PLUGIN_ROOTS.test(pkg))) missing.skipped.push(pkg)
        else if (/^\/Game\//i.test(pkg)) missing.game.push(pkg)
        else if (ENGINE_ROOTS.test(pkg)) missing.engine.push(pkg)
        else if (FORTNITE_PLUGIN_ROOTS.test(pkg)) missing.game.push(pkg)
        else {
          const parts = pkg.split('/').filter(Boolean)
          const k = findUnderOtherRoot(parts, byRel, dirs)
          if (k >= 0) {
            underOtherRoot++
            const prefix = parts.slice(0, k).join('/')
            otherRoots.set(prefix, (otherRoots.get(prefix) || 0) + 1)
          } else missing.project.push(pkg)
        }
      }
      items.push({
        name, rel: slash(f.rel), size: f.size, cat: c.cat, cls: c.cls, how: c.how, failed,
        missing: { project: missing.project.length, game: missing.game.length, engine: missing.engine.length, skipped: missing.skipped.length },
        gaps: { project: missing.project.slice(0, 40), game: missing.game.slice(0, 40), engine: missing.engine.slice(0, 40), skipped: missing.skipped.slice(0, 40) }
      })
    }
  }
  await Promise.all(Array.from({ length: 12 }, worker))
  items.sort((a, b) => a.rel.localeCompare(b.rel))
  const counts = {}
  for (const c of CATEGORIES) counts[c] = 0
  for (const it of items) counts[it.cat]++
  const rootList = Array.from(roots.entries()).sort((a, b) => b[1] - a[1]).map(e => e[0])
  const otherList = Array.from(otherRoots.entries()).sort((a, b) => b[1] - a[1]).map(e => e[0])
  return { folder: root, folderName, roots: rootList, otherRoots: otherList, counts, redirectors, total: items.length, nameTableFiles, textReadFiles, underOtherRoot, version, items }
}

// A project file's path without the project name in front, so /A/UEFN_Stuff/Props/X and /B/B/Props/X compare equal
function sameFileKey(pkg, folderName) {
  const parts = pkg.split('/').filter(Boolean)
  const first = (parts[0] || '').toLowerCase()
  let k = 1
  const second = (parts[1] || '').toLowerCase()
  if (second && (second === first || second === folderName.toLowerCase() || /^uefn_stuff\d*$/.test(second))) k = 2
  return parts.slice(k).join('/').toLowerCase()
}

// What the scanned files refer to but the folder does not hold, as one list: each missing package once, with the files that need it.
function missingReport(result) {
  const kinds = [
    ['project', 'Not in your folder (project files)'],
    ['game', 'Fortnite game files (need your Fortnite install)'],
    ['engine', 'Unreal Engine files (ship with Unreal, nothing to add)'],
    ['skipped', 'Skipped: effect types, HLOD layers, string tables and similar (nothing to export, no action needed)']
  ]
  const unique = {}
  const lines = ['UEFN MISSING REFERENCES', '=======================', 'folder: ' + result.folder, result.total + ' packages scanned']
  lines.push('read from the name table: ' + (result.nameTableFiles || 0) + ' files; read as plain text (older way, can list stray text as references): ' + (result.textReadFiles || 0) + ' files')
  if (result.underOtherRoot) lines.push(result.underOtherRoot + ' references point at files that are in your folder under another project name, so they are not counted as missing: ' + (result.otherRoots || []).slice(0, 8).map(r => '/' + r + '/').join(' '))
  lines.push('')
  const totals = {}
  for (const [key, title] of kinds) {
    // The same project file written under different project names is one missing file
    const by = new Map()
    for (const it of result.items) for (const pkg of it.gaps[key]) {
      const k = key === 'project' ? sameFileKey(pkg, result.folderName) : pkg
      if (!by.has(k)) by.set(k, { pkgs: new Set(), users: [] })
      const e = by.get(k)
      e.pkgs.add(pkg)
      if (!e.users.includes(it.name)) e.users.push(it.name)
    }
    unique[key] = by.size
    totals[key] = result.items.filter(it => it.missing[key] > 0).length
    lines.push(title + ': ' + by.size + ' missing, needed by ' + totals[key] + ' of your files')
    for (const e of Array.from(by.values()).sort((a, b) => Array.from(a.pkgs).sort()[0].localeCompare(Array.from(b.pkgs).sort()[0]))) {
      const names = Array.from(e.pkgs).sort()
      lines.push('  ' + names[0] + '   (needed by ' + e.users.slice(0, 3).join(', ') + (e.users.length > 3 ? ' and ' + (e.users.length - 3) + ' more' : '') + ')')
      if (names.length > 1) lines.push('    also written as: ' + names.slice(1).join(', '))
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
