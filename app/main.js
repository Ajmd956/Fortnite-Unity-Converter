const { app, BrowserWindow, ipcMain, dialog, shell, clipboard, nativeTheme, screen, nativeImage, session, safeStorage } = require('electron')
const meshThumb = require('./meshthumb')
const cg2glsl = require('./src/cg2glsl')
const { glbToFbx, lastSlots, lastInfo, reorderSpecSlots, glbUvSpan, applyUvSpan, spanForShader } = require('./glb2fbx')

function applyMeshSpan(glbFile, shaderRoot, meshCount, locked, log) {
  try {
    if (!fs.existsSync(shaderRoot)) return
    const m = glbUvSpan(glbFile)
    if (!m) {
      log('uv span: the mesh has no UV set, shaders keep the default span\n')
      return
    }
    for (const d of fs.readdirSync(shaderRoot, { withFileTypes: true })) {
      if (!d.isDirectory()) continue
      const file = path.join(shaderRoot, d.name, d.name + '.shader')
      if (!fs.existsSync(file) || locked.has(file)) continue
      const r = spanForShader(m, d.name)
      if (!r) continue
      const byName = !!r.slot
      if (!byName && meshCount !== 1) continue
      if (applyUvSpan(file, r.span)) {
        if (byName) locked.add(file)
        log('uv span: ' + d.name + ' set to ' + (+r.span.toPrecision(4)) + ' cm per UV' + (byName ? '' : ' (whole mesh)') + '\n')
      }
    }
  } catch (err) {
    log('uv span measurement failed, shaders keep the default span: ' + (err && err.message ? err.message : err) + '\n')
  }
}
const crypto = require('crypto')
const path = require('path')
const fs = require('fs')
const os = require('os')
const net = require('net')
const { spawn, spawnSync } = require('child_process')
const store = require('./store')
const uefn = require('./uefn')
const diagnose = require('./diagnose')
const { createUpdater, wasUpdated, compareVersions: compareReleaseVersions } = require('./updater')

let publicBuild = true
try { publicBuild = JSON.parse(fs.readFileSync(path.join(__dirname, 'build-flavor.json'), 'utf8')).public !== false } catch (e) { publicBuild = true }
const lockedReply = { ok: false, error: 'This mode is not available in the public release' }

// While the status service says this device may not use the app, the work itself is refused here too,
// so getting past the screen on top of the window does not get anything done
const RELAY_GATED = new Set(['engine:convert', 'niagara:convert', 'blueprint:convert', 'export:run', 'files:build', 'files:list', 'files:search', 'preview:open', 'pv:read', 'pv:save', 'uefn:scan', 'particle:fix', 'api:start', 'api:ensure', 'fnp:ensure', 'profile:fetchData'])
const handleIpc = ipcMain.handle.bind(ipcMain)
ipcMain.handle = (channel, fn) => handleIpc(channel, RELAY_GATED.has(channel)
  ? (...args) => !relayState.allowed && relayState.reason !== 'checking' ? { ok: false, error: 'This copy is locked right now' } : fn(...args)
  : fn)
const modeLocked = key => publicBuild && !(settings && settings.showExperimental && settings[key])

const appDir = app.isPackaged ? (process.env.PORTABLE_EXECUTABLE_DIR || path.dirname(process.execPath)) : __dirname
const root = path.join(app.getPath('documents'), 'Fortnite Unity Converter')
const conversionsDir = path.join(root, 'Shader Conversions')
const oldConversionsDir = path.join(root, 'Fortnite Conversions')
const particlesDir = path.join(root, 'Particle Conversions')
const blueprintsDir = path.join(root, 'Blueprint Conversions')
const fixedDir = path.join(root, 'Fixed Conversions')
const cacheDir = path.join(root, 'Cache')
const exportDefault = path.join(root, 'Exports')
const settingsFile = path.join(root, 'settings.json')

function exportDirNow() {
  const p = settings && settings.useExportsPath ? String(settings.exportsPath || '').trim() : ''
  return p ? path.resolve(p) : exportDefault
}

let win = null
let quitting = false
let settings = store.defaults
let current = null
let busy = false
let stopped = false
let buildingFiles = false
let fileIndex = null
let fileDirs = null
let fileContainers = []
let fileBuiltAt = 0

function migrateOldData() {
  const marker = path.join(root, '.migrated')
  if (path.resolve(appDir) === path.resolve(root) || fs.existsSync(marker)) return
  try {
    fs.mkdirSync(root, { recursive: true })
    for (const name of ['Fortnite Conversions', 'Cache', 'settings.json']) {
      const from = path.join(appDir, name)
      if (fs.existsSync(from)) {
        fs.cpSync(from, path.join(root, name === 'Fortnite Conversions' ? 'Shader Conversions' : name), { recursive: true, force: false, errorOnExist: false })
      }
    }
    fs.writeFileSync(marker, '', 'utf8')
  } catch (e) {}
}

function ensureFolders() {
  try {
    if (fs.existsSync(oldConversionsDir) && !fs.existsSync(conversionsDir)) fs.renameSync(oldConversionsDir, conversionsDir)
  } catch (e) {}
  fs.mkdirSync(conversionsDir, { recursive: true })
  fs.mkdirSync(particlesDir, { recursive: true })
  fs.mkdirSync(blueprintsDir, { recursive: true })
  fs.mkdirSync(fixedDir, { recursive: true })
  fs.mkdirSync(cacheDir, { recursive: true })
}

let logBuffer = ''
let logTimer = null

function flushLog() {
  logTimer = null
  const text = logBuffer
  logBuffer = ''
  if (text && win && !win.isDestroyed()) win.webContents.send('engine:log', text)
}

function send(channel, data) {
  if (channel === 'engine:log' && typeof data === 'string') {
    // Engine and Unity output arrives in many small pieces; one message every 60 ms keeps the window smooth
    logBuffer += data
    if (!logTimer) logTimer = setTimeout(flushLog, 60)
    return
  }
  if (logBuffer) flushLog()
  if (win && !win.isDestroyed()) win.webContents.send(channel, data)
}

const gameDir = path.join(root, 'Game Files')
const pathsFile = path.join(gameDir, 'paths2.txt')

function helperPath() {
  if (app.isPackaged) return path.join(process.resourcesPath, 'engine', 'FortniteFileLister.exe')
  return path.join(__dirname, 'engine', 'bin', 'FortniteFileLister.exe')
}

let archiveMemo = { key: null, at: 0, val: '' }
function findArchive() {
  const key = settings.fortniteArchive || ''
  if (archiveMemo.key === key && archiveMemo.val && Date.now() - archiveMemo.at < 30000) return archiveMemo.val
  const v = findArchiveNow()
  archiveMemo = { key, at: Date.now(), val: v }
  return v
}

function findArchiveNow() {
  const chosen = settings.fortniteArchive
  const prof = activeProfile()
  // Latest (On-Demand) has no folder, and a Custom profile only ever uses the folder typed into it
  if (prof && prof.fortniteVersion === 'LatestOnDemand') return ''
  if (prof && prof.fortniteVersion === 'Custom') return chosen && fs.existsSync(chosen) ? chosen : ''
  if (chosen && fs.existsSync(chosen)) return chosen
  try {
    const dat = path.join(process.env.ProgramData || 'C:\\ProgramData', 'Epic', 'UnrealEngineLauncher', 'LauncherInstalled.dat')
    const list = JSON.parse(fs.readFileSync(dat, 'utf8')).InstallationList || []
    const game = list.find(x => String(x.AppName).toLowerCase() === 'fortnite')
    if (game) {
      const paks = path.join(game.InstallLocation, 'FortniteGame', 'Content', 'Paks')
      if (fs.existsSync(paks)) return paks
    }
  } catch (e) {}
  for (const root of programRoots()) {
    for (const rel of [['Epic Games', 'Fortnite'], ['Fortnite']]) {
      const paks = path.join(root, ...rel, 'FortniteGame', 'Content', 'Paks')
      if (fs.existsSync(paks)) return paks
    }
  }
  return ''
}

// Program Files folders on the system drive first, then the same folders on the other drives
function programRoots() {
  const out = []
  const add = p => { if (p && !out.includes(p)) out.push(p) }
  add(process.env.ProgramFiles)
  add(process.env['ProgramFiles(x86)'])
  add('C:\\Program Files')
  for (let c = 68; c <= 90; c++) {
    const d = String.fromCharCode(c) + ':\\'
    add(d + 'Program Files')
    add(d + 'Epic Games')
    add(d + 'Games')
  }
  return out.filter(p => { try { return fs.existsSync(p) } catch (e) { return false } })
}

const PREFERRED_UNITY = '2022.3.22f1'

function versionKey(v) {
  const m = String(v).match(/^(\d+)\.(\d+)\.(\d+)([a-z])(\d+)/i)
  return m ? [+m[1], +m[2], +m[3], m[4].toLowerCase().charCodeAt(0), +m[5]] : [0, 0, 0, 0, 0]
}

function compareVersions(a, b) {
  const x = versionKey(a), y = versionKey(b)
  for (let i = 0; i < x.length; i++) if (x[i] !== y[i]) return x[i] - y[i]
  return 0
}

function findUnityNow() {
  const chosen = settings.unity
  if (chosen && fs.existsSync(chosen)) return chosen
  const found = []
  const hubDirs = []
  for (const root of programRoots()) {
    hubDirs.push(path.join(root, 'Unity', 'Hub', 'Editor'))
    hubDirs.push(path.join(root, 'Unity Hub', 'Editor'))
    const single = path.join(root, 'Unity', 'Editor', 'Unity.exe')
    if (fs.existsSync(single)) found.push({ v: '0', exe: single })
  }
  for (const dir of hubDirs) {
    let names = []
    try { names = fs.readdirSync(dir) } catch (e) { continue }
    for (const n of names) {
      const exe = path.join(dir, n, 'Editor', 'Unity.exe')
      if (fs.existsSync(exe)) found.push({ v: n, exe })
    }
  }
  if (!found.length) return ''
  const want = found.find(f => f.v === PREFERRED_UNITY)
  if (want) return want.exe
  found.sort((a, b) => compareVersions(b.v, a.v))
  return found[0].exe
}

// Fill in the Fortnite and Unity locations on its own when they are empty or no longer exist
function autoDetectPaths() {
  let changed = false
  try {
    if (!settings.fortniteArchive || !fs.existsSync(settings.fortniteArchive)) {
      const a = findArchiveNow()
      if (a && a !== settings.fortniteArchive) { settings.fortniteArchive = a; changed = true }
      const ap = activeProfile()
      if (a && ap && ap.fortniteVersion === 'LatestInstalled' && (!ap.archiveDirectory || !fs.existsSync(ap.archiveDirectory))) { ap.archiveDirectory = a; changed = true }
    }
    if (!settings.unity || !fs.existsSync(settings.unity)) {
      const u = findUnityNow()
      if (u && u !== settings.unity) { settings.unity = u; changed = true }
    }
  } catch (e) {}
  if (changed) { try { store.save(settingsFile, settings) } catch (e) {} }
  return changed
}

const collator =new Intl.Collator('en', { numeric: true, sensitivity: 'base' })

function typeOf(p) {
  const n = p.slice(p.lastIndexOf('/') + 1).split('.')[0].toLowerCase()
  if (/skeleton|^skel_/.test(n)) return 'Skeleton'
  if (/^(sm|sk|skm)_/.test(n)) return 'Mesh'
  if (/^mi_/.test(n)) return 'MaterialInstance'
  if (/^mf_/.test(n)) return 'MaterialFunction'
  if (/^m_/.test(n)) return 'Material'
  if (/^mpc_/.test(n)) return 'MaterialParameterCollection'
  if (/^t_/.test(n)) return 'Texture'
  if (/^(pa|pose)_|poseasset/.test(n)) return 'PoseAsset'
  if (/^(sw|sc|snd|sound)_|soundwave|soundcue/.test(n)) return 'Sound'
  if (/font/.test(n)) return 'Font'
  if (/^(anim|am|as)_|montage|animsequence/.test(n)) return 'Animation'
  if (/\/maps?\//i.test(p)) return 'Map'
  return 'Other'
}

const typesFile = path.join(gameDir, 'types.json')
const typeCache = new Map()
const typeMiss = new Set()
const typeInflight = new Map()
const typeWaiters = new Map()
let typeCacheDirty = false
let typeServer = null
let typeServerReady = null
let typeServerDead = false
let apiState = { state: 'off', text: '' }
const exportWaiters = new Map()

function catOf(c) {
  if (!c) return ''
  if (c === 'Material') return 'Material'
  if (/^MaterialFunction/.test(c)) return 'MaterialFunction'
  if (/MaterialInstance/.test(c)) return 'MaterialInstance'
  if (c === 'MaterialParameterCollection') return 'MaterialParameterCollection'
  if (/Texture/.test(c)) return 'Texture'
  if (c === 'StaticMesh' || c === 'SkeletalMesh') return 'Mesh'
  if (c === 'Skeleton') return 'Skeleton'
  if (c === 'PoseAsset') return 'PoseAsset'
  if (/^(Anim|BlendSpace)/.test(c) && !/Blueprint/.test(c)) return 'Animation'
  if (c === 'SoundAttenuation') return 'Other'
  if (/^Sound/.test(c)) return 'Sound'
  if (/^Font/.test(c)) return 'Font'
  if (c === 'World') return 'Map'
  return 'Other'
}

let typeCacheLoading = null
function loadTypeCache() {
  if (!typeCacheLoading) {
    typeCacheLoading = fs.promises.readFile(typesFile, 'utf8').then(t => {
      const obj = JSON.parse(t)
      for (const k in obj) if (!typeCache.has(k)) typeCache.set(k, obj[k])
    }).catch(() => {})
  }
  return typeCacheLoading
}

function saveTypeCache() {
  if (!typeCacheDirty) return
  typeCacheDirty = false
  try {
    fs.mkdirSync(gameDir, { recursive: true })
    const data = JSON.stringify(Object.fromEntries(typeCache))
    if (quitting) fs.writeFileSync(typesFile, data, 'utf8')
    else fs.promises.writeFile(typesFile, data, 'utf8').catch(() => {})
  } catch (e) {}
}

// The helper that is being stopped. A new one waits for it to exit, because the old one still holds the API port and would otherwise
// answer previews without the UEFN folder (the new one then reports "api: unavailable" and the app keeps talking to the old one).
let typeServerStopping = null
function stopTypeServer() {
  if (typeServer) {
    const old = typeServer
    typeServerStopping = new Promise(resolve => {
      const done = () => { if (typeServerStopping === wait) typeServerStopping = null; resolve() }
      old.once('close', done)
      setTimeout(done, 4000)
    })
    const wait = typeServerStopping
    try {
      old.kill()
    } catch (e) {}
  }
  typeServer = null
  typeServerReady = null
}

function setApi(state, text) {
  apiState = { state, text: text || '' }
  send('api:state', apiState)
}

function bridgePort() {
  const t = parseBridge(settings.bridge)
  return t && t.port ? t.port : 24320
}

// The profile chosen in Settings > Installation (same fields as Fortnite Porting's InstallationProfile). Its values are
// mirrored into the older flat settings (fortniteArchive, ueVersion, localTextures) so the rest of the app keeps working.
const keysFileName = path.join(gameDir, 'profile-keys.json')
const zeroKey = store.ZERO_KEY

function activeProfile() {
  const list = Array.isArray(settings.profiles) ? settings.profiles : []
  return list.find(p => p && p.id === settings.activeProfile) || list[0] || null
}

function cleanKey(k) {
  const hex = String(k || '').trim().replace(/^0x/i, '')
  return /^[0-9a-fA-F]{64}$/.test(hex) ? '0x' + hex.toUpperCase() : ''
}

function applyProfile() {
  const p = activeProfile()
  if (!p) return
  settings.activeProfile = p.id
  const custom = p.fortniteVersion === 'Custom'
  settings.fortniteArchive = p.archiveDirectory || ''
  settings.gameVersion = ''
  settings.ueVersion = custom ? String(p.unrealVersion || '').trim() : ''
  settings.localTextures = p.fortniteVersion === 'LatestInstalled' && p.useTextureStreaming === false
  // The profile's own keys: main key (custom only, like Fortnite Porting) and extra keys (every mode)
  let wrote = false
  try {
    const extra = (Array.isArray(p.extraKeys) ? p.extraKeys : []).map(cleanKey).filter(Boolean)
    const main = custom ? (cleanKey(p.mainKey) || (String(p.mainKey || '').trim() ? 'invalid' : zeroKey)) : ''
    if (custom || extra.length) {
      fs.mkdirSync(gameDir, { recursive: true })
      fs.writeFileSync(keysFileName, JSON.stringify({ mainKey: main, extraKeys: extra }, null, 2), 'utf8')
      wrote = true
    }
    if (!wrote && fs.existsSync(keysFileName)) fs.unlinkSync(keysFileName)
  } catch (e) {}
}

// Extra helper options from the selected installation profile
function versionArgs() {
  const out = []
  const p = activeProfile()
  if (!p) return out
  if (p.fortniteVersion === 'Custom') {
    out.push('--custom')
    const ue = String(p.unrealVersion || '').trim()
    if (ue) out.push('--ue', ue)
    if (p.useMappingsFile && p.mappingsFile && fs.existsSync(p.mappingsFile)) out.push('--mappings', p.mappingsFile)
  } else {
    if (p.useTextureStreaming === false) out.push('--local-textures')
    if (p.loadInstalledBundles === false) out.push('--no-bundles')
  }
  if (p.loadNaniteData === false) out.push('--no-nanite')
  if (p.gameLanguage && p.gameLanguage !== 'English') out.push('--language', p.gameLanguage)
  if (fs.existsSync(keysFileName)) out.push('--keys-file', keysFileName)
  return out
}

let noGameReason = ''

// The UEFN folder (loose uncooked files) is mounted in the helper beside the game archives.
let uefnScan = null
let looseMounted = ''
let uefnLaunch = ''
function looseArgs() {
  uefnLaunch = ''
  const folder = (uefnScan && uefnScan.folder) || settings.uefnFolder || ''
  if (!folder || !fs.existsSync(folder)) { looseMounted = ''; return [] }
  const roots = ((uefnScan && uefnScan.roots) || settings.uefnRoots || []).join(',')
  const prefixes = ((uefnScan && uefnScan.otherRoots) || settings.uefnPrefixes || []).join(',')
  looseMounted = folder + '|' + roots + '|' + prefixes
  uefnLaunch = folder
  const args = ['--loose', folder]
  if (roots) args.push('--loose-roots', roots)
  if (prefixes) args.push('--loose-prefixes', prefixes)
  return args
}

function startTypeServer() {
  if (typeServerReady) return typeServerReady
  if (typeServerStopping) {
    const p = typeServerStopping.then(() => (typeServerReady === p ? (typeServerReady = null, launchTypeServer()) : typeServerReady))
    typeServerReady = p
    return p
  }
  return launchTypeServer()
}
function launchTypeServer() {
  const helper = helperPath()
  const archive = findArchive()
  if (!fs.existsSync(helper)) return Promise.resolve(false)
  fs.mkdirSync(gameDir, { recursive: true })
  typeServerReady = new Promise(resolve => {
    let settled = false
    let buf = ''
    let child
    const finish = ok => {
      if (settled) return
      settled = true
      resolve(ok)
    }
    setApi('starting', 'Starting')
    noGameReason = ''
    try {
      child = spawn(helper, ['--serve', '--archive', archive || '', '--cache', gameDir, '--port', String(bridgePort()), ...versionArgs(), ...looseArgs()], { windowsHide: true })
      easeOff(child)
    } catch (e) {
      setApi('off', '')
      finish(false)
      return
    }
    typeServer = child
    if (uefnLaunch) send('engine:log', '[uefn] Helper started with the UEFN folder: ' + uefnLaunch + '\n')
    child.stdout.on('data', d => {
      buf += d.toString('utf8')
      const lines = buf.split(/\r?\n/)
      buf = lines.pop()
      for (const line of lines) {
        if (line === 'ready') finish(true)
        else if (line.startsWith('log: ')) send('engine:log', '[engine] ' + line.slice(5) + '\n')
        else if (line.startsWith('status: ')) setApi('starting', line.slice(8))
        else if (line.startsWith('api: ready')) setApi('ready', '')
        else if (line.startsWith('api: nofiles ')) {
          noGameReason = line.slice(13)
          send('engine:log', '[engine] The API is running without game files: ' + noGameReason + '\n')
        }
        else if (line.startsWith('api: unavailable')) {
          send('engine:log', '[engine] The API port was already in use' + (uefnLaunch ? ', so previews may not see the UEFN folder' : '') + '\n')
          pingBridge().then(ok => setApi(ok ? 'external' : 'failed', line.slice(17)))
        } else if (line.startsWith('error: ')) {
          setApi('failed', line.slice(7))
          finish(false)
        } else if (line.startsWith('type\t')) {
          const parts = line.split('\t')
          const w = typeWaiters.get(parts[1])
          if (w) {
            typeWaiters.delete(parts[1])
            w(parts[2] || '?')
          }
        } else if (line.startsWith('export\t')) {
          const parts = line.split('\t')
          const key = parts[1] + '\t' + parts[2]
          const w = exportWaiters.get(key)
          if (w) {
            exportWaiters.delete(key)
            w(parts[3] === 'ok' ? { ok: true, file: parts.slice(4).join('\t') } : { ok: false, error: parts.slice(4).join('\t') })
          }
        }
      }
    })
    child.stderr.on('data', () => {})
    child.on('error', () => {
      setApi('failed', 'The helper could not start')
      finish(false)
    })
    child.on('close', () => {
      finish(false)
      typeWaiters.forEach(w => w('?'))
      typeWaiters.clear()
      exportWaiters.forEach(w => w({ ok: false, error: 'the helper stopped' }))
      exportWaiters.clear()
      typeInflight.clear()
      if (typeServer === child) {
        typeServer = null
        typeServerReady = null
        if (apiState.state !== 'external') setApi('off', '')
      }
    })
  })
  return typeServerReady
}

function askType(p) {
  if (typeInflight.has(p)) return typeInflight.get(p)
  const key = p.slice(1)
  const pr = new Promise(resolve => {
    if (!typeServer) {
      resolve('?')
      return
    }
    typeWaiters.set(key, resolve)
    try {
      typeServer.stdin.write(key + '\n')
    } catch (e) {
      typeWaiters.delete(key)
      resolve('?')
    }
  }).then(c => {
    typeInflight.delete(p)
    return c
  })
  typeInflight.set(p, pr)
  return pr
}

function kindOf(p) {
  const c = typeCache.get(p)
  return c ? catOf(c) : typeOf(p)
}


function makeMatcher(search, regex) {
  const text = String(search || '').trim()
  if (!text) return null
  if (regex) {
    let re
    try {
      re = new RegExp(text, 'i')
    } catch (e) {
      return () => false
    }
    return s => re.test(s)
  }
  const tokens = text.toLowerCase().split(/\s+/)
  return (s, lower) => {
    const l = lower || s.toLowerCase()
    return tokens.every(t => l.includes(t))
  }
}

const yieldLoop = () => new Promise(r => setImmediate(r))
const CHUNK = 8000

async function buildDirs(lines, vfs) {
  const dirs = new Map()
  const node = key => {
    let n = dirs.get(key)
    if (!n) {
      n = { folders: new Set(), files: [], vfs: vfs ? new Set() : null, fileVfs: vfs ? [] : null }
      dirs.set(key, n)
    }
    return n
  }
  node('')
  for (let i = 0; i < lines.length; i++) {
    if (i % CHUNK === CHUNK - 1) await yieldLoop()
    const parts = lines[i].split('/')
    const v = vfs ? vfs[i] : 0
    let key = ''
    for (let j = 1; j < parts.length - 1; j++) {
      const n = node(key)
      n.folders.add(parts[j])
      if (vfs) n.vfs.add(v)
      key = key + '/' + parts[j]
    }
    const leaf = node(key)
    if (vfs) leaf.vfs.add(v)
    leaf.files.push(parts[parts.length - 1])
    if (vfs) leaf.fileVfs.push(v)
  }
  return dirs
}

let indexLoading = null
let indexGen = 0

function ensureIndex(force) {
  if (force) { indexGen++; indexLoading = null; fileIndex = null; fileDirs = null }
  if (fileIndex && fileDirs) return Promise.resolve()
  if (!indexLoading) indexLoading = loadIndex().finally(() => { indexLoading = null })
  return indexLoading
}

async function readListLines(file) {
  const raw = []
  let tail = ''
  const stream = fs.createReadStream(file, { encoding: 'utf8', highWaterMark: 4 * 1024 * 1024 })
  for await (const chunk of stream) {
    const data = tail + chunk
    let pos = 0
    for (;;) {
      const nl = data.indexOf('\n', pos)
      if (nl < 0) break
      let line = data.slice(pos, nl)
      if (line.charCodeAt(line.length - 1) === 13) line = line.slice(0, -1)
      if (line) raw.push(line)
      pos = nl + 1
    }
    tail = data.slice(pos)
  }
  if (tail.charCodeAt(tail.length - 1) === 13) tail = tail.slice(0, -1)
  if (tail) raw.push(tail)
  return raw
}

async function loadIndex() {
  const gen = indexGen
  try {
    const [raw] = await Promise.all([readListLines(pathsFile), loadTypeCache()])
    await yieldLoop()
    if (!raw.length || raw[0].startsWith('/')) throw new Error('old list')
    let sorted = true
    for (let i = 1; i < raw.length; i++) {
      if (i % (CHUNK * 4) === 0) await yieldLoop()
      if (raw[i - 1] > raw[i]) { sorted = false; break }
    }
    if (!sorted) { raw.sort(); await yieldLoop() }
    const hasVfs = raw[0].includes('\t')
    const lines = new Array(raw.length)
    let vfs = null
    let containers = []
    if (hasVfs) {
      vfs = new Uint16Array(raw.length)
      const ids = new Map()
      for (let i = 0; i < raw.length; i++) {
        if (i % CHUNK === CHUNK - 1) await yieldLoop()
        const cut = raw[i].indexOf('\t')
        lines[i] = '/' + (cut < 0 ? raw[i] : raw[i].slice(0, cut))
        const name = cut < 0 ? '' : raw[i].slice(cut + 1)
        let id = ids.get(name)
        if (id === undefined) {
          id = containers.length
          ids.set(name, id)
          containers.push({ id, name, count: 0 })
        }
        containers[id].count++
        vfs[i] = id
      }
      containers.sort((a, b) => collator.compare(a.name, b.name))
    } else {
      for (let i = 0; i < raw.length; i++) {
        if (i % (CHUNK * 4) === 0) await yieldLoop()
        lines[i] = '/' + raw[i]
      }
    }
    const index = new Array(lines.length)
    for (let i = 0; i < lines.length; i++) {
      if (i % CHUNK === CHUNK - 1) await yieldLoop()
      const p = lines[i]
      index[i] = { p, l: p.toLowerCase(), k: typeOf(p), v: vfs ? vfs[i] : -1 }
    }
    const dirs = await buildDirs(lines, vfs)
    const stamp = (await fs.promises.stat(pathsFile)).mtimeMs
    if (gen !== indexGen) return
    fileContainers = containers
    fileIndex = index
    fileDirs = dirs
    fileBuiltAt = stamp
  } catch (e) {
    if (gen !== indexGen) return
    send('engine:log', '[files] could not load the file list: ' + (e && e.message ? e.message : e) + '\n')
    fileIndex = null
    fileDirs = null
    fileContainers = []
    fileBuiltAt = 0
  }
}

function engineCommand() {
  if (app.isPackaged) {
    // The engine is packed as a folder (starts instantly); an older single-file engine is still found if that is what the build made
    const dir = path.join(process.resourcesPath, 'engine', 'FortniteUnityPorter', 'FortniteUnityPorter.exe')
    return { cmd: fs.existsSync(dir) ? dir : path.join(process.resourcesPath, 'engine', 'FortniteUnityPorter.exe'), pre: [] }
  }
  return {
    cmd: process.platform === 'win32' ? 'python' : 'python3',
    pre: [path.join(__dirname, 'engine', 'FortniteUnityPorter.py')]
  }
}

function shareSharedScripts(blueprintsDir) {
  const move = (fileName, sharedSub) => {
    try {
      const sharedDir = path.join(blueprintsDir, sharedSub)
      const shared = path.join(sharedDir, fileName)
      const copies = []
      for (const d of fs.readdirSync(blueprintsDir, { withFileTypes: true })) {
        if (!d.isDirectory() || d.name === 'Editor' || d.name === 'Scripts') continue
        const shaders = path.join(blueprintsDir, d.name, 'Shaders')
        const dirs = sharedSub === 'Editor' ? [path.join(shaders, 'Editor')] : [shaders]
        for (const dir of dirs) {
          const f = path.join(dir, fileName)
          if (fs.existsSync(f)) copies.push({ f, dir })
        }
      }
      if (!copies.length) return
      fs.mkdirSync(sharedDir, { recursive: true })
      if (!fs.existsSync(shared)) fs.copyFileSync(copies[0].f, shared)
      for (const c of copies) {
        fs.rmSync(c.f, { force: true })
        fs.rmSync(c.f + '.meta', { force: true })
        if (sharedSub === 'Editor') {
          try {
            if (!fs.readdirSync(c.dir).length) {
              fs.rmdirSync(c.dir)
              fs.rmSync(c.dir + '.meta', { force: true })
            }
          } catch (e) {}
        }
      }
    } catch (e) {}
  }
  move('PorterTextureSetup.cs', 'Editor')
  move('PorterObjectBounds.cs', 'Scripts')
}

function separateParticleHelpers(dir) {
  const moves = [
    ['Editor', 'PorterTextureSetup.cs', [['PorterTextureSetup', 'PorterParticleTextureSetup'], ['PorterTextureAuto', 'PorterParticleTextureAuto']]],
    ['Scripts', 'PorterObjectBounds.cs', [['PorterObjectBounds', 'PorterParticleObjectBounds']]]
  ]
  for (const [sub, file, renames] of moves) {
    try {
      const from = path.join(dir, sub, file)
      if (!fs.existsSync(from)) continue
      let text = fs.readFileSync(from, 'utf8')
      let to = file
      for (const [a, b] of renames) {
        text = text.split(a).join(b)
        to = to.split(a).join(b)
      }
      fs.writeFileSync(path.join(dir, sub, to), text)
      fs.rmSync(from, { force: true })
      fs.rmSync(from + '.meta', { force: true })
    } catch (e) {}
  }
}

function runEngine(args, extraEnv) {
  return new Promise(resolve => {
    const { cmd, pre } = engineCommand()
    const env = Object.assign({}, process.env, { PYTHONUNBUFFERED: '1', PYTHONIOENCODING: 'utf-8' }, extraEnv || {})
    if (settings.unity) env.UNITY_EDITOR = settings.unity
    let output = ''
    let child
    if (app.isPackaged && !fs.existsSync(cmd)) {
      send('engine:log', 'The conversion engine (FortniteUnityPorter.exe) is missing from the app. Windows Security may have removed it. Open Windows Security, Virus & threat protection, Protection history, restore FortniteUnityPorter.exe, add an exclusion for this app, then start it again.\n')
      resolve({ code: -1, output })
      return
    }
    try {
      child = spawn(cmd, pre.concat(args), { env, windowsHide: true })
      easeOff(child)
    } catch (e) {
      send('engine:log', 'could not start the engine: ' + e.message + '\n')
      resolve({ code: -1, output })
      return
    }
    current = child
    const onData = d => {
      const t = d.toString('utf8')
      output += t
      send('engine:log', t)
    }
    child.stdout.on('data', onData)
    child.stderr.on('data', onData)
    child.on('error', e => {
      send('engine:log', 'could not start the engine: ' + e.message + '\n')
      current = null
      resolve({ code: -1, output })
    })
    child.on('close', code => {
      current = null
      resolve({ code, output })
    })
  })
}

function pingBridge() {
  return new Promise(resolve => {
    const target = parseBridge(settings.bridge)
    if (!target) return resolve(false)
    const sock = net.createConnection(target)
    const done = ok => {
      sock.destroy()
      resolve(ok)
    }
    sock.setTimeout(800)
    sock.on('connect', () => done(true))
    sock.on('timeout', () => done(false))
    sock.on('error', () => done(false))
  })
}

function findFnp() {
  if (settings.fnpPath && fs.existsSync(settings.fnpPath)) return settings.fnpPath
  const names = ['FortnitePorting.exe', 'FortnitePorting.Avalonia.exe']
  const bases = [
    process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA, 'FortnitePorting'),
    process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA, 'Programs', 'FortnitePorting'),
    process.env.ProgramFiles && path.join(process.env.ProgramFiles, 'FortnitePorting'),
    process.env.USERPROFILE && path.join(process.env.USERPROFILE, 'Desktop', 'FortnitePorting'),
    process.env.USERPROFILE && path.join(process.env.USERPROFILE, 'Downloads', 'FortnitePorting')
  ].filter(Boolean)
  for (const b of bases) {
    for (const n of names) {
      const p = path.join(b, n)
      if (fs.existsSync(p)) return p
    }
  }
  return ''
}

function launchFnp(exe) {
  const dir = path.dirname(exe)
  try {
    if (process.platform === 'win32' && settings.minimizeFnp) {
      const env = Object.assign({}, process.env, { FNP_EXE: exe, FNP_DIR: dir })
      const ps = "Start-Process -FilePath $env:FNP_EXE -WorkingDirectory $env:FNP_DIR -WindowStyle Minimized"
      const c = spawn('powershell', ['-NoProfile', '-NonInteractive', '-Command', ps], { env, windowsHide: true, stdio: 'ignore' })
      c.on('error', () => {})
      c.unref()
    } else {
      const c = spawn(exe, [], { cwd: dir, detached: true, stdio: 'ignore' })
      c.on('error', () => {})
      c.unref()
    }
    return true
  } catch (e) {
    return false
  }
}

async function ensureFnp() {
  if (await pingBridge()) return { state: 'running' }
  if (!settings.autoStartFnp) return { state: 'off' }
  const exe = findFnp()
  if (!exe) return { state: 'nopath' }
  if (!launchFnp(exe)) return { state: 'failed', exe }
  for (let i = 0; i < 40; i++) {
    await new Promise(r => setTimeout(r, 750))
    if (await pingBridge()) return { state: 'started', exe }
  }
  return { state: 'timeout', exe }
}

function classifyFailure(output) {
  if (/the game's mapping file is not available/i.test(output)) return 'mappings'
  if (/helper could not read [^\r\n]*\(HTTP Error 5\d\d\): \S/i.test(output)) return 'unreadable'
  if (/HTTP Error 5\d\d/i.test(output)) return 'error'
  if (/Connection refused|actively refused|urlopen error|timed out|Remote end closed|Connection reset|Connection aborted|getaddrinfo/i.test(output)) return 'unreachable'
  if (/HTTP Error 4\d\d/i.test(output)) return 'missing'
  return ''
}

function noticeFor(kinds) {
  if (kinds.includes('unreachable')) return {
    title: 'The API stopped responding',
    body: 'The connection to the API dropped while converting. Try again in a moment.'
  }
  if (kinds.includes('mappings')) return {
    title: 'Mapping file not available',
    body: "This game version needs a mapping file (.usmap) to read its materials, and none is loaded. Some versions have no mapping file online. Put one named custom.usmap (or custom.<version>.usmap) in Documents\\Fortnite Unity Converter\\Game Files, or pick it in the profile's Mappings File setting, then try again."
  }
  if (kinds.includes('unreadable')) return {
    title: "The API couldn't read that material",
    body: "The API is running but failed while reading the material. The reason is in the log. Other materials may still convert."
  }
  if (kinds.includes('error')) return {
    title: "Looks like Fortnite's down",
    body: "The API couldn't load that material, which usually means Fortnite's data isn't available right now. Shaders can't be converted at this time. Please try again later."
  }
  if (kinds.includes('missing')) return {
    title: "Couldn't find that material",
    body: "The API is running but doesn't know that path. Check the path, and make sure the API has finished loading, then try again."
  }
  return null
}

function parseBridge(url) {
  try {
    const u = new URL(url)
    return { host: u.hostname, port: Number(u.port) || 80 }
  } catch (e) {
    return null
  }
}

async function listShaders() {
  ensureFolders()
  const ents = (await fs.promises.readdir(conversionsDir, { withFileTypes: true })).filter(e => e.isDirectory())
  const rows = await Promise.all(ents.map(async ent => {
    const dir = path.join(conversionsDir, ent.name)
    const shader = path.join(dir, ent.name + '.shader')
    const cache = path.join(cacheDir, ent.name)
    const [st, tex, hasCache] = await Promise.all([
      fs.promises.stat(shader).catch(() => null),
      fs.promises.readdir(path.join(dir, 'Textures')).catch(() => []),
      fs.promises.access(cache).then(() => true, () => false)
    ])
    if (!st) return null
    return { name: ent.name, dir, shader, textures: tex.length, hasCache, cache, modified: st.mtimeMs }
  }))
  const out = rows.filter(Boolean)
  out.sort((a, b) => b.modified - a.modified)
  return out
}

function createWindow() {
  const wa = screen.getPrimaryDisplay().workAreaSize
  win = new BrowserWindow({
    width: Math.min(1600, wa.width),
    height: Math.min(900, wa.height),
    minWidth: 1000,
    minHeight: 660,
    frame: false,
    show: false,
    backgroundColor: '#0D0C12',
    autoHideMenuBar: true,
    title: 'Fortnite Unity Converter',
    icon: path.join(__dirname, 'assets', 'icon.ico'),
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
      spellcheck: false,
      devTools: !app.isPackaged
    }
  })
  // The window only ever shows the app's own page: no pop-ups, and no navigating away from it (a dropped file would otherwise open in it)
  win.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  win.webContents.on('will-navigate', e => e.preventDefault())
  win.once('ready-to-show', () => {
    win.show()
    loadTypeCache().then(() => { if (fs.existsSync(pathsFile)) ensureIndex().catch(() => {}) })
    startUpdateChecks()
  })
  win.on('closed', () => { previewWins.forEach(w => { if (!w.isDestroyed()) w.destroy() }) })
  win.on('maximize', () => send('win:state', true))
  win.on('unmaximize', () => send('win:state', false))
  win.loadFile(path.join(__dirname, 'src', 'index.html'))
}

/* ---------- updates ---------- */
let updater = null
let updateOffered = null
let updateTimer = null

const devUpdateUrl = !app.isPackaged && process.env.FUC_DEV_UPDATE_URL ? String(process.env.FUC_DEV_UPDATE_URL).replace(/\/$/, '') : ''
const devMode = !!devUpdateUrl
const devVersion = devMode ? String(process.env.FUC_DEV_VERSION || '').trim() : ''
const devUpdatedFrom = devMode ? String(process.env.FUC_DEV_UPDATED || '').trim() : ''

function appVer() {
  return devVersion || app.getVersion()
}

function updateExePath() {
  if (devMode) return path.join(app.getPath('temp'), 'fuc-dev-test.exe')
  if (!app.isPackaged) return ''
  return process.env.PORTABLE_EXECUTABLE_FILE || process.execPath
}

function readBundledNotes() {
  try { return fs.readFileSync(path.join(__dirname, 'release-notes.txt'), 'utf8').replace(/\r/g, '').trim() } catch (e) { return '' }
}

function initUpdater() {
  if (updater) return updater
  let repo = ''
  try { repo = String(JSON.parse(fs.readFileSync(path.join(__dirname, 'update.json'), 'utf8')).repo || '').trim() } catch (e) {}
  updater = createUpdater({
    repo,
    currentVersion: appVer(),
    exePath: updateExePath(),
    tempDir: app.getPath('temp'),
    getToken: () => settings.updateToken,
    apiBase: devMode ? devUpdateUrl : undefined,
    webBase: devMode ? devUpdateUrl : undefined
  })
  return updater
}

function offerPayload(o) {
  return { version: o.version, name: o.name, size: o.size, notes: o.notes, published: o.published, current: appVer(), test: devMode }
}

let updateRetries = 0

async function runUpdateCheck(manual) {
  if (!updateExePath()) return { status: 'unsupported' }
  if (!manual && settings.checkUpdates === false && !devMode) return { status: 'off' }
  try {
    const found = await initUpdater().check()
    updateRetries = 0
    if (!found) {
      initUpdater().discardDownloaded()
      if (updateOffered) {
        updateOffered = null
        send('update:cleared', true)
      }
      return { status: 'latest', current: appVer() }
    }
    const isNew = !updateOffered || updateOffered.version !== found.version
    updateOffered = found
    // Start fetching the update now, quietly, so installing it later is nearly instant
    if (settings.prefetchUpdates !== false) initUpdater().download().catch(() => {})
    if (isNew || manual) send('update:available', Object.assign({ manual: !!manual }, offerPayload(found)))
    return { status: 'available', version: found.version, current: appVer() }
  } catch (e) {
    if (!manual && updateRetries < 3) {
      updateRetries++
      setTimeout(() => runUpdateCheck(false), 5 * 60 * 1000)
    }
    return { status: e && e.code ? e.code : 'error', current: appVer() }
  }
}

function startUpdateChecks() {
  const exe = updateExePath()
  if (exe) fs.promises.rm(path.join(path.dirname(exe), path.basename(exe, '.exe') + '.update.exe.part'), { force: true }).catch(() => {})
  setTimeout(() => runUpdateCheck(false), devMode ? 1500 : 6000)
  if (!updateTimer) updateTimer = setInterval(pollUpdate, 30 * 1000)
}

let polling = false
let lastFullCheck = 0

// Every 30 seconds ask only for the latest release tag. The full (rate-limited) check runs
// only when that tag is newer than this app, and never more than once every 2 minutes.
async function pollUpdate() {
  if (polling || !updateExePath() || (settings.checkUpdates === false && !devMode)) return
  polling = true
  try {
    const tag = await initUpdater().peekLatest()
    if (!tag || compareReleaseVersions(tag, appVer()) <= 0) return
    if (updateOffered && compareReleaseVersions(updateOffered.version, tag) >= 0) return
    if (Date.now() - lastFullCheck < 2 * 60 * 1000) return
    lastFullCheck = Date.now()
    await runUpdateCheck(false)
  } catch (e) {
  } finally {
    polling = false
  }
}

// Set at startup when this is the first run after an update; the page asks for it once and then it is gone
let justUpdated = null
let updatedMeta = null

ipcMain.handle('app:updated', () => {
  const j = justUpdated
  justUpdated = null
  if (j) updatedMeta = j
  return j ? { version: j.version, from: j.from } : null
})

ipcMain.handle('app:releasenotes', async () => {
  const j = updatedMeta || { version: appVer(), from: '', notes: '' }
  try {
    const list = await initUpdater().notesSince(j.from, j.version)
    if (list.length) return { ok: true, version: j.version, list }
  } catch (e) {}
  if (j.notes) return { ok: true, version: j.version, list: [{ version: 'v' + j.version, notes: j.notes }] }
  const bundled = readBundledNotes()
  if (bundled) return { ok: true, version: j.version, list: [{ version: 'v' + j.version, notes: bundled }] }
  return { ok: false }
})

ipcMain.handle('update:pending', () => (updateOffered ? offerPayload(updateOffered) : null))
ipcMain.handle('update:check', () => runUpdateCheck(true))
ipcMain.handle('app:version', () => ({ version: appVer(), canUpdate: !!updateExePath(), test: devMode }))

ipcMain.handle('update:download', async () => {
  const u = initUpdater()
  try {
    const file = await u.download(p => send('update:progress', p))
    send('update:progress', { done: true, test: devMode })
    if (devMode) {
      u.discardDownloaded()
      return { ok: true, test: true }
    }
    // keep the notes of this update so the new version can show them even when it starts offline
    if (updateOffered && updateOffered.notes) {
      settings.pendingNotes = String(updateOffered.notes).slice(0, 4000)
      settings.pendingFor = String(updateOffered.version || '').replace(/^v/i, '')
      try { store.save(settingsFile, settings) } catch (e) {}
    }
    const script = u.applyScript(file, updateExePath())
    spawn('cmd.exe', ['/c', script], { detached: true, stdio: 'ignore', windowsHide: true }).unref()
    setTimeout(() => app.quit(), 600)
    return { ok: true }
  } catch (e) {
    return { ok: false, error: e && e.message ? e.message : 'The update failed.' }
  }
})

ipcMain.handle('win:minimize', e => { const w = BrowserWindow.fromWebContents(e.sender); if (w) w.minimize() })
ipcMain.handle('win:toggle-maximize', e => {
  const w = BrowserWindow.fromWebContents(e.sender)
  if (!w) return false
  if (w.isMaximized()) w.unmaximize(); else w.maximize()
  return w.isMaximized()
})
ipcMain.handle('win:close', e => { const w = BrowserWindow.fromWebContents(e.sender); if (w) w.close() })

const gotLock = app.requestSingleInstanceLock()

if (!gotLock) {
  app.whenReady().then(() => {
    const w = new BrowserWindow({
      width: 420,
      height: 380,
      frame: false,
      resizable: false,
      maximizable: false,
      minimizable: false,
      autoHideMenuBar: true,
      backgroundColor: '#181620',
      title: 'Fortnite Unity Converter',
      icon: path.join(__dirname, 'assets', 'icon.ico'),
      webPreferences: { contextIsolation: true, nodeIntegration: false }
    })
    w.loadFile(path.join(__dirname, 'src', 'running.html'))
  })
} else {
  app.on('second-instance', () => {
    if (win && !win.isDestroyed()) {
      if (win.isMinimized()) win.restore()
      win.show()
      win.focus()
    }
  })
  app.whenReady().then(() => {
    migrateOldData()
    ensureFolders()
    const hadSettings = fs.existsSync(settingsFile)
    settings = store.load(settingsFile)
    {
      let scrubbed = false
      ;['aiHelperOn', 'aiKeyStored', 'aiProvider', 'aiKeys', 'aiModels', 'aiCustomUrl', 'aiModel', 'aiFixModel'].forEach(k => {
        if (k in settings) { delete settings[k]; scrubbed = true }
      })
      if (scrubbed) { try { store.save(settingsFile, settings) } catch (e) {} }
    }
    if (devMode) {
      if (devUpdatedFrom) justUpdated = { version: appVer(), from: devUpdatedFrom, notes: '' }
    } else {
      const cur = app.getVersion()
      const prev = String(settings.lastVersion || '')
      if (wasUpdated({ packaged: app.isPackaged, prev, cur, hadSettings })) {
        justUpdated = { version: cur, from: prev, notes: settings.pendingFor === cur ? String(settings.pendingNotes || '') : '' }
      }
      if (prev !== cur || settings.pendingNotes || settings.pendingFor) {
        settings.lastVersion = cur
        settings.pendingNotes = ''
        settings.pendingFor = ''
        try { store.save(settingsFile, settings) } catch (e) {}
      }
    }
    applyProfile()
    autoDetectPaths()
    // The app never needs camera, microphone, location or similar access, so refuse any request for it
    session.defaultSession.setPermissionRequestHandler((_wc, _permission, done) => done(false))
    applyPresence()
    createWindow()
    scheduleRelaySync()
  })
}

app.on('before-quit', () => {
  rpcStop()
  quitting = true
  saveTypeCache()
  stopTypeServer()
})

app.on('window-all-closed', () => {
  if (current) current.kill()
  app.quit()
})

ipcMain.handle('app:info', () => ({
  root,
  conversions: conversionsDir,
  particles: particlesDir,
  blueprints: blueprintsDir,
  fixed: fixedDir,
  cache: cacheDir,
  exports: exportDirNow(),
  packaged: app.isPackaged,
  publicBuild
}))

ipcMain.handle('startup:check', () => {
  ensureFolders()
  const { cmd, pre } = engineCommand()
  let engine = false
  if (app.isPackaged) {
    engine = fs.existsSync(cmd)
  } else {
    const r = spawnSync(cmd, ['--version'], { windowsHide: true })
    engine = !r.error && fs.existsSync(pre[0])
  }
  return { engine, helper: fs.existsSync(helperPath()), archive: !!findArchive() }
})

ipcMain.handle('app:relaunch', () => { app.relaunch(); app.exit(0) })

ipcMain.handle('app:reset', () => {
  settings = Object.assign({}, store.defaults, { lastVersion: app.getVersion() })
  store.save(settingsFile, settings)
  app.relaunch()
  app.exit(0)
})

function publicSettings() {
  const out = Object.assign({}, settings)
  ;['aiHelperOn','aiKeyStored','aiProvider','aiKeys','aiModels','aiCustomUrl','aiModel','aiFixModel'].forEach(k => { delete out[k] })
  return out
}

ipcMain.handle('settings:get', () => publicSettings())

ipcMain.handle('settings:set', (_e, next) => {
  if (!next || typeof next !== 'object' || Array.isArray(next)) return publicSettings()
  next = Object.assign({}, next)
  const before = settings.bridge || ''
  settings = Object.assign({}, settings, next)
  if ('profiles' in next || 'activeProfile' in next) applyProfile()
  if ('discordPresence' in next) applyPresence()
  // Changing a profile does not restart the API by itself; the Reload button does that. Only the address restarts it.
  if (typeServer && before !== (settings.bridge || '')) {
    stopTypeServer()
    setTimeout(() => ensureApi().catch(() => {}), 2000)
  }
  store.save(settingsFile, settings)
  return publicSettings()
})

// Fetch Data (same as Fortnite Porting): keys and mappings for one Fortnite version from their service
ipcMain.handle('profile:fetchData', async (_e, version) => {
  const v = String(version || '').trim()
  if (!/^[0-9][0-9A-Za-z.\-]{0,24}$/.test(v)) return { ok: false, error: 'fetch' }
  const pick = (o, ...names) => { for (const n of names) if (o && o[n] !== undefined) return o[n]; return undefined }
  try {
    const res = await fetch('https://api.fortniteporting.app/v2/fortnite/versions/' + encodeURIComponent(v), { headers: { 'User-Agent': 'FortniteUnityConverter' }, signal: AbortSignal.timeout(20000) })
    if (!res.ok) return { ok: false, error: 'fetch' }
    const j = await res.json()
    const keys = pick(j, 'keys', 'Keys') || {}
    const main = pick(keys, 'mainKey', 'MainKey') || {}
    const mainKey = cleanKey(pick(main, 'key', 'Key'))
    if (!mainKey) return { ok: false, error: 'fetch' }
    const extraKeys = (pick(keys, 'extraKeys', 'ExtraKeys') || []).map(k => cleanKey(pick(k, 'key', 'Key'))).filter(Boolean)
    const out = { ok: true, version: String(pick(j, 'version', 'Version') || v), mainKey, extraKeys, mappingsFile: '', mappingsFound: false, mappingsError: false }
    const maps = pick(j, 'mappings', 'Mappings')
    const url = maps && pick(maps, 'url', 'Url')
    if (url) {
      out.mappingsFound = true
      const md5 = String(pick(maps, 'md5Hash', 'Md5Hash') || '').toLowerCase()
      const target = path.join(gameDir, String(url).split('/').pop().split('?')[0])
      const same = () => { try { return crypto.createHash('md5').update(fs.readFileSync(target)).digest('hex') === md5 } catch (e) { return false } }
      if (!(fs.existsSync(target) && md5 && same())) {
        try {
          fs.mkdirSync(gameDir, { recursive: true })
          const r = await fetch(url, { headers: { 'User-Agent': 'FortniteUnityConverter' }, signal: AbortSignal.timeout(120000) })
          if (!r.ok) throw new Error('http')
          fs.writeFileSync(target, Buffer.from(await r.arrayBuffer()))
        } catch (e) {
          out.mappingsError = true
          return out
        }
      }
      out.mappingsFile = target
    }
    return out
  } catch (e) {
    return { ok: false, error: 'fetch' }
  }
})

// The same two checks Fortnite Porting's archive directory validator does
ipcMain.handle('profile:checkArchive', (_e, dir) => {
  try {
    if (!dir || !fs.existsSync(dir) || !fs.statSync(dir).isDirectory()) return 'Archive directory must exist.'
    const files = fs.readdirSync(dir)
    if (!files.some(f => /\.pak|\.sig|\.ucas|\.utoc/.test(f))) return 'Archive directory must contain valid game files. (*.pak, *.sig, *.ucas, *.utoc)'
    return ''
  } catch (e) { return 'Archive directory must exist.' }
})

ipcMain.handle('dialog:mappings', async () => {
  const r = await dialog.showOpenDialog({ properties: ['openFile'], filters: [{ name: 'Mappings', extensions: ['usmap'] }] })
  return r.canceled ? '' : r.filePaths[0]
})

ipcMain.handle('game:reload', async () => {
  if (buildingFiles) return { ok: false, error: 'busy' }
  applyProfile()
  { const p = activeProfile(); if (p && p.fortniteVersion === 'LatestOnDemand') { stopTypeServer(); return { ok: false, error: 'ondemand' } } }
  try { store.save(settingsFile, settings) } catch (e) {}
  stopTypeServer()
  // Forget everything read from the previous game files so nothing from the old build is shown
  typeCache.clear()
  typeMiss.clear()
  typeCacheDirty = false
  try { fs.rmSync(typesFile, { force: true }) } catch (e) {}
  try { fs.rmSync(pathsFile, { force: true }) } catch (e) {}
  archiveMemo = { key: null, at: 0, val: '' }
  ensureIndex(true).catch(() => {})
  setTimeout(() => ensureApi().catch(() => {}), 1500)
  return { ok: true }
})

// The Files tab reads one index at a time: the game archives, or the scanned UEFN folder
let fileSource = 'game'
let gameHold = null
async function applyUefnIndex() {
  const r = uefnScan
  const lines = r ? r.items.map(it => '/' + r.folderName + '/' + it.rel.replace(/\\/g, '/')) : []
  const index = lines.map((p, i) => {
    const cls = r.items[i].cls
    if (cls && cls !== 'Other') typeCache.set(p, cls)
    return { p, l: p.toLowerCase(), k: typeOf(p), v: -1 }
  })
  fileIndex = r ? index : []
  fileDirs = await buildDirs(lines, null)
  fileContainers = []
  fileBuiltAt = Date.now()
}
ipcMain.handle('files:source', async (_e, src) => {
  src = src === 'uefn' ? 'uefn' : 'game'
  if (src === fileSource) return { source: fileSource, folder: settings.uefnFolder || '' }
  if (src === 'uefn') {
    gameHold = { fileIndex, fileDirs, fileContainers, fileBuiltAt }
    fileSource = 'uefn'
    await applyUefnIndex()
  } else {
    fileSource = 'game'
    if (gameHold) { fileIndex = gameHold.fileIndex; fileDirs = gameHold.fileDirs; fileContainers = gameHold.fileContainers; fileBuiltAt = gameHold.fileBuiltAt }
    gameHold = null
  }
  return { source: fileSource, folder: settings.uefnFolder || '' }
})

ipcMain.handle('files:info', async () => {
  if (fileSource === 'uefn') return { helper: fs.existsSync(helperPath()), archive: 'uefn', count: fileIndex ? fileIndex.length : 0, containers: 0, builtAt: fileBuiltAt, building: false }
  if (!fileIndex && fs.existsSync(pathsFile)) await ensureIndex()
  return {
    helper: fs.existsSync(helperPath()),
    archive: findArchive(),
    count: fileIndex ? fileIndex.length : 0,
    containers: fileContainers.length,
    builtAt: fileBuiltAt,
    building: buildingFiles
  }
})

function vfsFilter(q) {
  const ids = Array.isArray(q.containers) ? q.containers.filter(n => Number.isInteger(n)) : []
  return ids.length && fileContainers.length ? new Set(ids) : null
}

function overlaps(a, set) {
  if (!a) return true
  for (const v of a) if (set.has(v)) return true
  return false
}

ipcMain.handle('files:containers', async () => {
  if (!fileIndex) await ensureIndex()
  return fileContainers.map(c => ({ id: c.id, name: c.name, count: c.count }))
})

ipcMain.handle('files:list', async (_e, q) => {
  if (!fileDirs) await ensureIndex()
  const dir = q.dir || ''
  const node = fileDirs && fileDirs.get(dir)
  if (!node) return { folders: [], files: [], total: 0 }
  const only = vfsFilter(q)
  const info = name => {
    const child = fileDirs.get(dir + '/' + name)
    return { name, folders: child.folders.size, files: child.files.length }
  }
  if (q.foldersOnly) return { folders: Array.from(node.folders).sort(collator.compare).map(info) }
  const match = makeMatcher(q.search, q.regex)
  const type = q.type || 'All'
  let folders = []
  if (type === 'All') {
    folders = Array.from(node.folders)
      .filter(n => (!match || match(dir + '/' + n)) && (!only || overlaps(fileDirs.get(dir + '/' + n).vfs, only)))
      .sort(collator.compare)
      .map(info)
  }
  if (!match && !only && type === 'All') {
    if (!node.sorted || node.sortedFor !== node.files.length) {
      node.sorted = node.files.slice().sort(collator.compare)
      node.sortedFor = node.files.length
    }
    const shown = node.sorted.slice(0, 2000)
    // A file being jumped to is listed even when it sorts past the limit
    if (q.focus && !shown.includes(q.focus) && node.sorted.includes(q.focus)) shown.unshift(q.focus)
    const quick = shown.map(n => {
      const p = dir + '/' + n
      return { n, t: kindOf(p), c: typeCache.get(p) || '' }
    })
    return { folders, files: quick, total: node.sorted.length }
  }
  const files = []
  for (let i = 0; i < node.files.length; i++) {
    const n = node.files[i]
    if (only && node.fileVfs && !only.has(node.fileVfs[i])) continue
    const p = dir + '/' + n
    if (match && !match(p)) continue
    const t = kindOf(p)
    if (type !== 'All' && t !== type) continue
    files.push({ n, t, c: typeCache.get(p) || '' })
  }
  files.sort((x, y) => collator.compare(x.n, y.n))
  return { folders, files: files.slice(0, 2000), total: files.length }
})

ipcMain.handle('files:search', async (_e, q) => {
  if (!fileIndex) await ensureIndex()
  const only = vfsFilter(q)
  const match = fileIndex && (makeMatcher(q.query, q.regex) || (only ? () => true : null))
  if (!match) return { results: [], total: 0 }
  const limit = Math.min(Number(q.limit) || 1000, 2000)
  const offset = Math.max(Number(q.offset) || 0, 0)
  const results = []
  let total = 0
  for (const f of fileIndex) {
    if (only && !only.has(f.v)) continue
    if (!match(f.p, f.l)) continue
    total++
    if (total > offset && results.length < limit) {
      const c = typeCache.get(f.p) || ''
      results.push({ p: f.p, t: c ? catOf(c) : f.k, c })
    }
  }
  return { results, total }
})

ipcMain.handle('files:types', async (_e, paths) => {
  const list = Array.isArray(paths) ? paths.filter(p => typeof p === 'string' && p.startsWith('/')).slice(0, 200) : []
  const need = list.filter(p => !typeCache.has(p) && !typeMiss.has(p))
  if (need.length && !typeServerDead) {
    const ok = await startTypeServer()
    if (!ok) typeServerDead = true
    else {
      const work = Promise.all(need.map(p => askType(p).then(c => {
        if (c && c !== '?') {
          typeCache.set(p, c)
          typeCacheDirty = true
        } else typeMiss.add(p)
      })))
      await Promise.race([work, new Promise(r => setTimeout(r, 60000))])
      saveTypeCache()
    }
  }
  return list.map(p => {
    const c = typeCache.get(p) || ''
    return { p, c, t: c ? catOf(c) : typeOf(p) }
  })
})

const DISCORD_PORT = 24331
let discordWait = null

function discordClientId() {
  try {
    const j = JSON.parse(fs.readFileSync(path.join(__dirname, 'discord.json'), 'utf8'))
    return /^[0-9]{15,25}$/.test(String(j.clientId || '')) ? String(j.clientId) : ''
  } catch (e) { return '' }
}

function stopDiscordWait(result) {
  const w = discordWait
  if (!w) return
  discordWait = null
  clearTimeout(w.timer)
  try { w.server.close() } catch (e) {}
  w.done(result)
}

const DISCORD_PAGE = `<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Fortnite Unity Converter</title><style>
*{box-sizing:border-box}
html,body{height:100%;margin:0}
body{background:#0D0C12;color:#DDD8F0;font-family:'Segoe UI',system-ui,-apple-system,sans-serif;display:flex;align-items:center;justify-content:center;text-align:center}
main{width:560px;max-width:calc(100vw - 32px)}
.ic{width:64px;height:64px;margin:0 auto 34px;border-radius:50%;border:3px solid #953BF8;display:flex;align-items:center;justify-content:center;box-shadow:0 0 24px #953BF840,inset 0 0 14px #953BF826;color:#953BF8;transition:border-color .2s,color .2s,box-shadow .2s}
.ic svg{width:30px;height:30px;display:block}
.ic.bad{border-color:#686490;color:#A8A4C0;box-shadow:none}
.ic.wait{border-color:#2F2D3C;color:#686490;box-shadow:none}
h1{margin:0;font-size:24px;line-height:32px;font-weight:600;color:#DDD8F0}
.s{margin:12px 0 0;font-size:16px;line-height:24px;color:#A8A4C0}
hr{border:0;border-top:1px solid #1F1D28;width:480px;max-width:100%;margin:39px auto 33px}
.f{margin:0;font-size:12px;line-height:16px;color:#686490}
</style></head><body><main><div class="ic wait" id="ic"></div><h1 id="t">Signing In</h1><p class="s" id="s">Finishing sign in with Discord</p><hr><p class="f" id="f">This only takes a moment.</p></main><script>
var CHECK='<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12.5l4.5 4.5L19 7.5"/></svg>';
var CROSS='<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"><path d="M6.5 6.5l11 11M17.5 6.5l-11 11"/></svg>';
function show(ok){
  var ic=document.getElementById("ic");
  ic.className="ic"+(ok?"":" bad");
  ic.innerHTML=ok?CHECK:CROSS;
  document.title=ok?"Authentication Complete":"Sign In Failed";
  document.getElementById("t").textContent=ok?"Authentication Complete":"Sign In Failed";
  document.getElementById("s").textContent=ok?"You've successfully authenticated with Fortnite Unity Converter":"Discord did not finish signing you in";
  document.getElementById("f").textContent=ok?"You can close this tab and return to the app.":"Go back to the app and try again.";
}
var h=new URLSearchParams(location.hash.slice(1));
var body=JSON.stringify({token:h.get("access_token")||"",state:h.get("state")||"",error:new URLSearchParams(location.search).get("error")||""});
try{history.replaceState(null,"","/callback")}catch(e){}
fetch("/token",{method:"POST",headers:{"Content-Type":"application/json"},body:body}).then(function(r){return r.json()}).then(function(j){show(!!j.ok)}).catch(function(){show(false)});
</script></body></html>`

function discordProfile(user) {
  const name = String(user.global_name || user.username || 'Discord user').slice(0, 64)
  let avatar = ''
  if (user.avatar && /^[a-z0-9_]+$/i.test(user.avatar)) avatar = 'https://cdn.discordapp.com/avatars/' + user.id + '/' + user.avatar + '.png?size=128'
  else avatar = 'https://cdn.discordapp.com/embed/avatars/' + (Number(BigInt(user.id) >> 22n) % 6) + '.png'
  const username = String(user.username || '').replace(/[^A-Za-z0-9._]/g, '').slice(0, 32)
  return { id: String(user.id), name, username, avatar }
}

ipcMain.handle('account:get', () => settings.account || null)

ipcMain.handle('account:signout', () => {
  stopDiscordWait({ ok: false, error: 'cancelled' })
  settings.account = null
  store.save(settingsFile, settings)
  return true
})

ipcMain.handle('account:cancel', () => {
  stopDiscordWait({ ok: false, error: 'cancelled' })
  return true
})

ipcMain.handle('account:signin', () => new Promise(resolve => {
  const clientId = discordClientId()
  if (!clientId) { resolve({ ok: false, error: 'setup' }); return }
  stopDiscordWait({ ok: false, error: 'cancelled' })
  const state = crypto.randomBytes(16).toString('hex')
  const redirect = 'http://127.0.0.1:' + DISCORD_PORT + '/callback'
  const server = require('http').createServer((req, res) => {
    const u = new URL(req.url, 'http://127.0.0.1')
    if (req.method === 'GET' && u.pathname === '/callback') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' })
      res.end(DISCORD_PAGE)
      return
    }
    if (req.method === 'POST' && u.pathname === '/token') {
      let body = ''
      req.on('data', c => { body += c; if (body.length > 8192) req.destroy() })
      req.on('end', async () => {
        let ok = false
        try {
          const d = JSON.parse(body)
          if (d.state === state && /^[A-Za-z0-9._-]{10,200}$/.test(d.token || '')) {
            const r = await fetch('https://discord.com/api/v10/users/@me', { headers: { Authorization: 'Bearer ' + d.token, 'User-Agent': 'FortniteUnityConverter' }, signal: AbortSignal.timeout(15000) })
            if (r.ok) {
              const prof = discordProfile(await r.json())
              prof.ticket = await relayTicket(d.token)
              settings.account = prof
              store.save(settingsFile, settings)
              ok = true
              stopDiscordWait({ ok: true, account: prof })
              try { if (win && !win.isDestroyed()) { if (win.isMinimized()) win.restore(); win.focus() } } catch (e) {}
            }
          }
        } catch (e) {}
        res.writeHead(200, { 'Content-Type': 'application/json' })
        res.end(JSON.stringify({ ok }))
        if (!ok) stopDiscordWait({ ok: false, error: 'failed' })
      })
      return
    }
    res.writeHead(404)
    res.end()
  })
  server.on('error', () => resolve({ ok: false, error: 'port' }))
  server.listen(DISCORD_PORT, '127.0.0.1', () => {
    discordWait = { server, done: resolve, timer: setTimeout(() => stopDiscordWait({ ok: false, error: 'timeout' }), 180000) }
    const url = 'https://discord.com/oauth2/authorize?response_type=token&client_id=' + clientId + '&scope=identify&redirect_uri=' + encodeURIComponent(redirect) + '&state=' + state
    shell.openExternal(url)
  })
}))

// Discord Rich Presence: talks to the Discord app on this PC over its local pipe, like Fortnite Porting's setting
let rpc = null
let rpcRetry = null
let presenceText = 'Home'
const presenceStart = Date.now()

function rpcFrame(op, data) {
  const body = Buffer.from(JSON.stringify(data), 'utf8')
  const head = Buffer.alloc(8)
  head.writeInt32LE(op, 0)
  head.writeInt32LE(body.length, 4)
  return Buffer.concat([head, body])
}

function rpcSend() {
  if (!rpc || !rpc.ready) return
  const activity = { details: 'Fortnite Unity Converter', state: presenceText, timestamps: { start: presenceStart } }
  try { rpc.sock.write(rpcFrame(1, { cmd: 'SET_ACTIVITY', args: { pid: process.pid, activity }, nonce: crypto.randomBytes(8).toString('hex') })) } catch (e) {}
}

function rpcStop() {
  clearTimeout(rpcRetry)
  rpcRetry = null
  const r = rpc
  rpc = null
  if (r) { try { r.sock.destroy() } catch (e) {} }
}

function rpcConnect(index) {
  if (process.platform !== 'win32' || settings.discordPresence === false) return
  const clientId = discordClientId()
  if (!clientId) return
  if (index > 9) { rpcRetry = setTimeout(() => rpcConnect(0), 30000); return }
  const sock = net.connect('\\\\?\\pipe\\discord-ipc-' + index)
  const me = { sock, ready: false }
  let buf = Buffer.alloc(0)
  let opened = false
  sock.on('connect', () => {
    opened = true
    rpc = me
    sock.write(rpcFrame(0, { v: 1, client_id: clientId }))
  })
  sock.on('data', chunk => {
    buf = Buffer.concat([buf, chunk])
    while (buf.length >= 8) {
      const op = buf.readInt32LE(0)
      const len = buf.readInt32LE(4)
      if (len < 0 || len > 65536) { sock.destroy(); return }
      if (buf.length < 8 + len) break
      let msg = null
      try { msg = JSON.parse(buf.slice(8, 8 + len).toString('utf8')) } catch (e) {}
      buf = buf.slice(8 + len)
      if (op === 3) { try { sock.write(rpcFrame(4, msg || {})) } catch (e) {} }
      else if (op === 2) { sock.destroy(); return }
      else if (msg && msg.evt === 'READY') { me.ready = true; rpcSend() }
    }
  })
  sock.on('error', () => {
    if (!opened) rpcConnect(index + 1)
  })
  sock.on('close', () => {
    if (!opened || rpc !== me) return
    rpc = null
    if (settings.discordPresence !== false) rpcRetry = setTimeout(() => rpcConnect(0), 30000)
  })
}

function applyPresence() {
  rpcStop()
  if (settings.discordPresence !== false) rpcConnect(0)
}

// Checks in with the project's status service at launch and then every few seconds, so a lock or
// maintenance notice reaches an app that's already open. With no connection the app stays closed,
// otherwise turning Wi-Fi off would get around a lock.
let relaySecret = null
try { relaySecret = require('./relay-secret.json').clientSecret || null } catch (e) {}
const RELAY_URL = 'https://relay.ajmd87.workers.dev/v1/sync'
let relayState = { allowed: !relaySecret, reason: relaySecret ? 'checking' : null, tier: 1, posture: 'clear', message: '', disabled: [], news: [] }
let relayFingerprint = null

function getRelayFingerprint() {
  if (relayFingerprint) return relayFingerprint
  let seed = ''
  try {
    const out = require('child_process').execSync('reg query "HKLM\\SOFTWARE\\Microsoft\\Cryptography" /v MachineGuid', { windowsHide: true }).toString()
    const m = out.match(/MachineGuid\s+REG_SZ\s+([0-9a-fA-F-]+)/)
    if (m) seed = m[1]
  } catch (e) {}
  if (!seed) {
    const idFile = path.join(app.getPath('userData'), 'relay-id.txt')
    try { seed = fs.readFileSync(idFile, 'utf8').trim() } catch (e) {}
    if (!seed) {
      seed = crypto.randomBytes(16).toString('hex')
      try { fs.writeFileSync(idFile, seed, 'utf8') } catch (e) {}
    }
  }
  relayFingerprint = crypto.createHash('sha256').update('fuc-relay-v1:' + seed).digest('hex')
  return relayFingerprint
}

// At Discord sign-in the status service asks Discord who the token belongs to and hands back a ticket.
// Without that ticket an account ID is ignored, so nobody can pose as the owner or a friend
async function relayTicket(token) {
  if (!relaySecret) return ''
  try {
    const res = await relayPost(RELAY_URL.replace('/sync', '/link'), { fingerprint: getRelayFingerprint(), token })
    return res.ok ? String((await res.json()).ticket || '') : ''
  } catch (e) { return '' }
}

function relayPost(url, data) {
  const body = JSON.stringify(data)
  const sig = crypto.createHmac('sha256', relaySecret).update(body).digest('hex')
  return fetch(url, { method: 'POST', headers: { 'content-type': 'application/json', 'x-r-sig': sig }, body, signal: AbortSignal.timeout(8000) })
}

const RELAY_TICK = 1500
let relayEvery = 30000 // the service sends the real interval with each reply
let relayNext = 0
let relayBusy = false
let relayFails = 0

function setRelayState(next) {
  if (JSON.stringify(next) === JSON.stringify(relayState)) return
  relayState = next
  send('relay:update', relayState)
}

function relayLost(reason) {
  setRelayState(Object.assign({}, relayState, { allowed: false, reason, message: '' }))
}

async function doRelaySync() {
  if (!relaySecret || relayBusy) return
  relayBusy = true
  try {
    const a = settings.account
    const account = a && a.ticket ? { id: a.id, name: a.name, avatar: a.avatar, ticket: a.ticket } : undefined
    const attestHash = crypto.createHash('sha256').update(fs.readFileSync(__filename)).digest('hex')
    const res = await relayPost(RELAY_URL, { fingerprint: getRelayFingerprint(), buildVersion: appVer(), attestHash, account })
    if (!res.ok) throw Object.assign(new Error('HTTP ' + res.status), { answered: true })
    const j = await res.json()
    relayFails = 0
    relayEvery = Math.min(60, Math.max(3, Number(j.poll) || 30)) * 1000
    setRelayState({ allowed: j.allowed !== false, reason: j.reason || null, tier: j.tier || 1, posture: j.posture || 'clear', message: j.message || '', disabled: Array.isArray(j.disabled) ? j.disabled : [], news: Array.isArray(j.news) ? j.news : [] })
  } catch (e) {
    // One dropped request is not worth closing the app over; two in a row is
    relayFails++
    if (relayFails >= 2 || relayState.reason === 'checking') relayLost(e.answered || e.name === 'TimeoutError' ? 'unreachable' : 'offline')
  }
  relayBusy = false
  relayNext = Date.now() + (relayFails ? 5000 : relayEvery)
}

function scheduleRelaySync() {
  if (!relaySecret) return
  doRelaySync()
  let wasOnline = true
  setInterval(() => {
    // Windows knows at once when Wi-Fi goes off, without asking the server
    const online = require('electron').net.isOnline()
    if (!online) relayLost('offline')
    else if (!wasOnline || Date.now() >= relayNext) doRelaySync()
    wasOnline = online
  }, RELAY_TICK)
}

ipcMain.handle('relay:get', () => relayState)

ipcMain.handle('presence:set', (_e, text) => {
  presenceText = String(text || 'Home').slice(0, 64)
  rpcSend()
  return true
})

ipcMain.handle('clipboard:write', (_e, text) => {
  clipboard.writeText(String(text || ''))
  return true
})

ipcMain.handle('files:build', async () => {
  if (buildingFiles) return { ok: false, error: 'busy' }
  const helper = helperPath()
  if (!fs.existsSync(helper)) return { ok: false, error: 'no-helper' }
  const archive = findArchive()
  if (!archive) return { ok: false, error: 'no-archive' }
  buildingFiles = true
  fs.mkdirSync(gameDir, { recursive: true })
  const args = ['--archive', archive, '--out', pathsFile, '--cache', gameDir, ...versionArgs()]
  const result = await new Promise(resolve => {
    let error = ''
    let done = 0
    let buf = ''
    const handle = line => {
      if (line.startsWith('status: ')) send('files:status', line.slice(8))
      else if (line.startsWith('error: ')) error = line.slice(7)
      else if (line.startsWith('done: ')) done = parseInt(line.slice(6), 10) || 0
      else if (line.startsWith('log: ')) send('engine:log', '[engine] ' + line.slice(5) + '\n')
    }
    let child
    try {
      child = spawn(helper, args, { windowsHide: true })
      easeOff(child)
    } catch (e) {
      resolve({ ok: false, error: 'spawn' })
      return
    }
    child.stdout.on('data', d => {
      buf += d.toString('utf8')
      const lines = buf.split(/\r?\n/)
      buf = lines.pop()
      lines.forEach(handle)
    })
    let errTail = ''
    child.stderr.on('data', d => {
      errTail = (errTail + d.toString('utf8')).slice(-1500)
    })
    child.on('error', () => resolve({ ok: false, error: 'spawn' }))
    child.on('close', code => {
      if (buf) handle(buf)
      const detail = errTail.trim().replace(/\s+/g, ' ')
      send('engine:log', '[files] reader exit ' + code + ', files listed ' + done + (error ? ', error: ' + error : '') + (detail ? ', details: ' + detail : '') + '\n')
      if (code === 0 && done) resolve({ ok: true, count: done })
      else resolve({ ok: false, error: error || (detail ? 'the file reader stopped (exit ' + code + '): ' + detail.slice(-300) : code === 0 ? 'the file reader found no files to list' : 'the file reader stopped (exit ' + code + ')') })
    })
  })
  buildingFiles = false
  if (result.ok) {
    typeServerDead = false
    typeCache.clear()
    typeMiss.clear()
    typeCacheDirty = false
    try {
      fs.unlinkSync(typesFile)
    } catch (e) {}
    await ensureIndex(true)
  }
  return result
})

let apiStarting = null

function apiHelperReady() {
  return fs.existsSync(helperPath())
}

async function ensureApi() {
  if (await pingBridge()) {
    if (apiState.state === 'off' || apiState.state === 'failed') setApi('external', '')
    return { state: 'running' }
  }
  if (apiStarting) return apiStarting
  apiStarting = (async () => {
    if (settings.autoStartApi !== false && apiHelperReady()) {
      const ready = startTypeServer()
      const outcome = await Promise.race([
        ready.then(ok => (ok ? 'mounted' : 'dead')),
        new Promise(r => setTimeout(() => r('wait'), 20 * 60 * 1000))
      ])
      if (outcome === 'mounted') {
        for (let i = 0; i < 40; i++) {
          if (await pingBridge()) return { state: 'started' }
          await new Promise(r => setTimeout(r, 250))
        }
        return { state: 'timeout' }
      }
      if (outcome === 'wait') return { state: 'timeout' }
    }
    if (settings.autoStartFnp) {
      const r = await ensureFnp()
      if (r.state === 'running' || r.state === 'started') {
        setApi('external', '')
        return r
      }
      return r
    }
    return { state: apiHelperReady() ? 'failed' : 'nohelper' }
  })()
  try {
    return await apiStarting
  } finally {
    apiStarting = null
  }
}

ipcMain.handle('bridge:ping', () => pingBridge())
ipcMain.handle('api:state', () => apiState)
ipcMain.handle('api:start', () => {
  ensureApi().then(async r => {
    if (await pingBridge()) {
      if (apiState.state !== 'ready') setApi(apiState.state === 'starting' ? 'ready' : apiState.state, '')
      return
    }
    const text = {
      nohelper: fs.existsSync(helperPath()) ? 'Fortnite was not found. Set the game archive folder in Settings.' : 'The built-in API is not included in this build.',
      failed: apiState.text || 'The API could not start.',
      timeout: 'Still loading the game files.',
      off: 'The API is turned off in Settings.'
    }[r.state]
    setApi('failed', text || apiState.text || '')
  })
  return true
})
ipcMain.handle('api:ensure', () => ensureApi())

ipcMain.handle('fnp:ensure', () => ensureFnp())

function isNiagara(p) {
  const t = String(p || '').trim()
  const base = t.slice(t.lastIndexOf('/') + 1).split('.')[0]
  if (/^NS_/i.test(base)) return true
  return typeCache.get(t) === 'NiagaraSystem' || typeCache.get(packagePath(t)) === 'NiagaraSystem'
}

async function beginRun(label) {
  busy = true
  stopped = false
  ensureFolders()
  send('engine:state', { running: true, label: label })
  if (!(await pingBridge())) {
    send('engine:log', 'The API is not up yet, starting it. The first start reads the game files and can take a minute...\n')
    const started = await ensureApi()
    if (!(await pingBridge())) {
      busy = false
      send('engine:state', { running: false, label: '' })
      const hints = {
        nohelper: "The built-in API isn't installed and the game files couldn't be found. Set the game archive folder under Settings, then Game API, and make sure the app was built with the .NET SDK installed.",
        failed: apiState.text === 'no-mappings' ? "The mappings file (.usmap) couldn't be downloaded, and the game files can't be read without it. Check your internet connection and try again. If it keeps failing, put a .usmap file named custom.usmap in Documents\\Fortnite Unity Converter\\Game Files." : apiState.text ? 'The API could not start: ' + apiState.text : 'The API could not start. Check the game archive folder under Settings, then try again.',
        timeout: 'The API is still loading the game files, or Fortnite looks down. Wait a moment and try again.',
        nopath: "The API couldn't start and the fallback program wasn't found. Set the game archive folder under Settings.",
        off: 'The API is turned off. Turn on Start the API under Settings, then try again.'
      }
      send('app:notice', {
        title: "Can't reach the API",
        body: hints[started.state] || 'The API is not responding. Please try again later.'
      })
      return { ok: false, error: 'no-bridge' }
    }
  }
  return null
}

ipcMain.handle('engine:convert', async (_e, payload) => {
  if (busy) return { ok: false, error: 'busy' }
  const materials = (payload.materials || []).map(m => m.trim()).filter(Boolean)
  if (!materials.length) return { ok: false, error: 'no materials' }
  const fail = await beginRun('Converting shaders')
  if (fail) return fail
  let converted = 0
  let attempted = materials.length
  const made = []
  const kinds = []
  const convertMaterial = async (p, name, outDir) => {
    const args = ['--bridge', settings.bridge, '--material', p, '--out', outDir, '--cache', cacheDir, '--material-file']
    if (name) args.push('--name', name)
    const res = await runEngine(args)
    const m = res.output.match(/wrote (.+?)\.shader/)
    if (!m) {
      const kind = classifyFailure(res.output)
      if (kind) kinds.push(kind)
      return null
    }
    const shader = path.join(outDir, m[1], m[1] + '.shader')
    if (!fs.existsSync(shader)) return null
    if (/building the approximate fallback shader/.test(res.output)) send('engine:log', m[1] + ': converted as APPROXIMATE. This game version has no editor graph for the material, so it uses a generic shader built from its textures and values.\n')
    converted++
    const row = { name: m[1], shader, dir: path.dirname(shader) }
    made.push(row)
    return row
  }
  for (let i = 0; i < materials.length; i++) {
    if (stopped) break
    send('engine:log', '\n[' + (i + 1) + '/' + materials.length + '] ' + materials[i] + '\n')
    if (isNiagara(materials[i])) {
      attempted--
      send('engine:log', 'skipped: this is a Niagara system. Use the Particle Converter button in the Converter tab for it.\n')
      continue
    }
    await convertMaterial(materials[i], payload.name && materials.length === 1 ? payload.name : '', conversionsDir)
  }
  if (made.length) installShaderGui(conversionsDir)
  if (made.length && !stopped) await swapShaderScriptsForDlls(conversionsDir)
  busy = false
  send('engine:state', { running: false, label: '' })
  const lost = made.filter(r => r.missing && r.missing.length)
  for (const r of lost) send('engine:log', '\n' + r.name + ': ' + r.missing.length + ' material' + (r.missing.length === 1 ? '' : 's') + ' not converted (' + r.missing.join(', ') + '). Those parts draw with the fallback shader in Unity.\n')
  send('engine:log', '\nfinished: ' + converted + ' of ' + attempted + ' converted\n')
  if (made.length && payload && payload.toUnity) mirrorToUnity(made, conversionsDir, 'Shaders')
  if (made.length) send('convert:done', { shaders: made, total: attempted })
  if (!made.length && !stopped) {
    const notice = noticeFor(kinds)
    if (notice) send('app:notice', notice)
  }
  return { ok: true, converted, total: attempted }
})


ipcMain.handle('niagara:convert', async (_e, payload) => {
  if (modeLocked('expParticle')) return lockedReply
  if (busy) return { ok: false, error: 'busy' }
  const materials = (payload.materials || []).map(m => m.trim()).filter(Boolean)
  if (!materials.length) return { ok: false, error: 'no systems' }
  const fail = await beginRun('Converting Niagara')
  if (fail) return fail
  const systems = []
  for (const m of materials) {
    if (isNiagara(m)) systems.push(m)
    else send('engine:log', '\nskipped: ' + m + ' is not a Niagara system (NS_...). Use the Shader Converter button in the Converter tab for materials.\n')
  }
  if (!systems.length) {
    busy = false
    send('engine:state', { running: false, label: '' })
    send('engine:log', '\nfinished: 0 of ' + materials.length + ' converted\n')
    return { ok: true, converted: 0, total: materials.length }
  }
  return runPropQueue(systems, payload, '--particle-system', particlesDir, 'Particle Conversions')
})


function unityScriptsDir() {
  return app.isPackaged ? path.join(process.resourcesPath, 'engine', 'unity') : path.join(__dirname, 'engine', 'unity')
}

function copyIfChanged(from, to) {
  try {
    const a = fs.statSync(from)
    if (fs.existsSync(to)) {
      const b = fs.statSync(to)
      if (a.size === b.size && Math.floor(a.mtimeMs / 1000) <= Math.floor(b.mtimeMs / 1000)) return
    }
    fs.mkdirSync(path.dirname(to), { recursive: true })
    fs.copyFileSync(from, to)
    fs.utimesSync(to, a.atime, a.mtime)
  } catch (e) {}
}

function syncTree(from, to, accept) {
  let list = []
  try { list = fs.readdirSync(from, { withFileTypes: true }) } catch (e) { return }
  for (const d of list) {
    const a = path.join(from, d.name)
    const b = path.join(to, d.name)
    if (d.isDirectory()) syncTree(a, b, accept)
    else if (!accept || accept(d.name)) copyIfChanged(a, b)
  }
}

// Loading and converting run just below normal priority, so the rest of the PC stays responsive
function easeOff(child) {
  const os = require('os')
  try { if (child.pid) os.setPriority(child.pid, os.constants.priority.PRIORITY_BELOW_NORMAL) } catch (e) {}
}

function runUnity(exe, args) {
  return new Promise(resolve => {
    let child
    try {
      child = spawn(exe, args, { windowsHide: true })
    } catch (e) {
      resolve({ code: -1, error: e.message })
      return
    }
    current = child
    const timer = setTimeout(() => { try { child.kill() } catch (e) {} }, 30 * 60 * 1000)
    child.on('error', e => {
      clearTimeout(timer)
      current = null
      resolve({ code: -1, error: e.message })
    })
    child.on('close', code => {
      clearTimeout(timer)
      current = null
      resolve({ code })
    })
  })
}

const DLL_SOURCES = {
  Runtime: ['TimeOfDayController.cs', 'PorterSkyRig.cs', 'PorterSkyLighting.cs', 'PorterHeightFog.cs', 'PorterObjectBounds.cs'],
  Editor: ['TimeOfDayOverlay.cs', 'PorterTextureSetup.cs', 'PorterObjectBoundsMenu.cs', 'PorterShaderGUI.cs']
}
const DLL_GUIDS = { 'PorterRuntime.dll': 'a7c3e1d94b2f4a6e8c15d0b39f72e4a1', 'PorterEditor.dll': 'b8d4f2ea5c304b7f9d26e1c40a83f5b2' }
const DLL_COVERED = new Set(DLL_SOURCES.Runtime.concat(DLL_SOURCES.Editor))
let dllBuild = null
let dllFailed = false

function dllMeta(name) {
  const editorOnly = name === 'PorterEditor.dll'
  return [
    'fileFormatVersion: 2',
    'guid: ' + DLL_GUIDS[name],
    'PluginImporter:',
    '  externalObjects: {}',
    '  serializedVersion: 2',
    '  iconMap: {}',
    '  executionOrder: {}',
    '  defineConstraints: []',
    '  isPreloaded: 0',
    '  isOverridable: 1',
    '  isExplicitlyReferenced: 0',
    '  validateReferences: 1',
    '  platformData:',
    '  - first:',
    '      Any: ',
    '    second:',
    '      enabled: ' + (editorOnly ? 0 : 1),
    '      settings: {}',
    '  - first:',
    '      Editor: Editor',
    '    second:',
    '      enabled: 1',
    '      settings:',
    '        DefaultValueInitialized: true',
    '  userData: ',
    '  assetBundleName: ',
    '  assetBundleVariant: ',
    ''
  ].join('\n')
}

function dllSourceHash(exe) {
  const dir = unityScriptsDir()
  const h = crypto.createHash('sha1')
  h.update(path.basename(path.dirname(path.dirname(exe))))
  for (const f of ['PorterDllBuild.cs'].concat(DLL_SOURCES.Runtime, DLL_SOURCES.Editor)) h.update(fs.readFileSync(path.join(dir, f)))
  return h.digest('hex').slice(0, 16)
}

// The runtime and editor scripts compile once, in a hidden Unity project, into two DLLs that keep the same IDs forever.
// The result is cached by script contents and Unity version, so later conversions reuse it instantly.
function ensureScriptDlls() {
  if (dllFailed) return Promise.resolve(null)
  if (!dllBuild) {
    dllBuild = buildScriptDlls().catch(e => {
      send('engine:log', 'The script library was not built (' + (e && e.message ? e.message : e) + '), so the scripts ship as .cs files instead.\n')
      return null
    }).then(r => {
      if (!r) dllFailed = true
      dllBuild = null
      return r
    })
  }
  return dllBuild
}

async function buildScriptDlls() {
  const exe = findUnityNow()
  if (!exe) return null
  const scripts = unityScriptsDir()
  const key = dllSourceHash(exe)
  const base = path.join(app.getPath('userData'), 'script-dlls')
  const cache = path.join(base, key)
  const ready = () => Object.keys(DLL_GUIDS).every(n => fs.existsSync(path.join(cache, n)))
  if (ready()) return cache
  send('engine:state', { running: true, label: 'Preparing the script library' })
  send('engine:log', '\nUnity: compiling the Porter script library once (first run only, this can take a minute)...\n')
  const proj = path.join(os.tmpdir(), 'porter_dll_build_project')
  const log = path.join(proj, 'dll_build.log')
  fs.mkdirSync(proj, { recursive: true })
  if (!fs.existsSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'))) {
    await runUnity(exe, ['-batchmode', '-quit', '-logFile', log, '-createProject', proj])
    if (stopped) return null
    if (!fs.existsSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'))) throw new Error('Unity could not create the build project')
  }
  fs.rmSync(path.join(proj, 'PorterDllSource'), { recursive: true, force: true })
  for (const sub of Object.keys(DLL_SOURCES)) {
    fs.mkdirSync(path.join(proj, 'PorterDllSource', sub), { recursive: true })
    for (const f of DLL_SOURCES[sub]) fs.copyFileSync(path.join(scripts, f), path.join(proj, 'PorterDllSource', sub, f))
  }
  fs.mkdirSync(path.join(proj, 'Assets', 'Editor'), { recursive: true })
  fs.copyFileSync(path.join(scripts, 'PorterDllBuild.cs'), path.join(proj, 'Assets', 'Editor', 'PorterDllBuild.cs'))
  const verdict = path.join(proj, 'PorterDllBuild.txt')
  fs.rmSync(verdict, { force: true })
  await runUnity(exe, ['-batchmode', '-nographics', '-logFile', log, '-projectPath', proj, '-executeMethod', 'PorterDllBuild.Run'])
  if (stopped) return null
  let said = ''
  try { said = fs.readFileSync(verdict, 'utf8') } catch (e) {}
  if (!/^OK/.test(said)) throw new Error((said.split(/\r?\n/).slice(1, 4).join(' ') || 'Unity did not finish') + ' Unity log: ' + log)
  const out = path.join(proj, 'PorterDllOut')
  fs.mkdirSync(cache, { recursive: true })
  for (const n of Object.keys(DLL_GUIDS)) {
    fs.copyFileSync(path.join(out, n), path.join(cache, n))
    fs.writeFileSync(path.join(cache, n + '.meta'), dllMeta(n))
  }
  try {
    for (const d of fs.readdirSync(base)) if (d !== key) fs.rmSync(path.join(base, d), { recursive: true, force: true })
  } catch (e) {}
  return ready() ? cache : null
}

function installScriptDlls(cache, destDir) {
  fs.mkdirSync(destDir, { recursive: true })
  for (const n of Object.keys(DLL_GUIDS)) {
    fs.copyFileSync(path.join(cache, n), path.join(destDir, n))
    fs.writeFileSync(path.join(destDir, n + '.meta'), dllMeta(n))
  }
}

function dropCoveredScripts(dir) {
  for (const f of DLL_COVERED) {
    fs.rmSync(path.join(dir, f), { force: true })
    fs.rmSync(path.join(dir, f + '.meta'), { force: true })
  }
}

function installShaderGui(outDir) {
  try {
    const to = path.join(outDir, 'Editor', 'PorterShaderGUI.cs')
    fs.mkdirSync(path.dirname(to), { recursive: true })
    fs.copyFileSync(path.join(unityScriptsDir(), 'PorterShaderGUI.cs'), to)
  } catch (e) {
    send('engine:log', 'The shader inspector script was not copied (' + e.message + '), so these shaders show Unity\'s default inspector.\n')
  }
}

async function swapShaderScriptsForDlls(outDir) {
  const hasScripts = fs.existsSync(path.join(outDir, 'Editor', 'PorterTextureSetup.cs')) || fs.existsSync(path.join(outDir, 'PorterObjectBounds.cs'))
  if (!hasScripts) return
  const cache = await ensureScriptDlls()
  if (!cache) return
  try {
    installScriptDlls(cache, path.join(outDir, 'Shared'))
    dropCoveredScripts(outDir)
    dropCoveredScripts(path.join(outDir, 'Editor'))
    try {
      if (!fs.readdirSync(path.join(outDir, 'Editor')).filter(n => !/\.meta$/i.test(n)).length) {
        fs.rmSync(path.join(outDir, 'Editor'), { recursive: true, force: true })
        fs.rmSync(path.join(outDir, 'Editor.meta'), { force: true })
      }
    } catch (e) {}
    send('engine:log', 'The texture setup, object bounds and shader inspector scripts ship as a precompiled library in the Shared folder: drag Shared into your Unity project with the shaders.\n')
  } catch (e) {}
}

function stripParticleScripts(outDir) {
  for (const n of ['Editor', 'Scripts']) {
    try {
      fs.rmSync(path.join(outDir, n), { recursive: true, force: true })
      fs.rmSync(path.join(outDir, n + '.meta'), { force: true })
    } catch (e) {}
  }
}

function readbackByFolder(lines) {
  const byFolder = new Map()
  let folder = null
  for (const line of lines) {
    const saved = line.match(/^Porter: saved .*\/([^/]+)\/[^/]+\.prefab\s*$/)
    if (saved) folder = saved[1]
    else if (folder && /^COMPARE Unity /.test(line)) {
      if (!byFolder.has(folder)) byFolder.set(folder, [])
      byFolder.get(folder).push(line)
    }
  }
  return byFolder
}

async function buildBlueprintPrefabs(made, outDir, rootName) {
  const built = new Set()
  const exe = findUnityNow()
  if (!exe) {
    if (rootName === 'Particle Conversions') {
      stripParticleScripts(outDir)
      send('engine:log', '\nNo Unity editor was found, so the prefab was not built. Set the Unity Editor in App Settings, Installation, then convert again. No scripts are added to the ' + rootName + ' folder.\n')
      return built
    }
    send('engine:log', '\nNo Unity editor was found, so the prefab was not built here. Copy the ' + rootName + ' folder into your Unity project and it builds there. To build it here, set the Unity Editor in App Settings, Installation.\n')
    return built
  }
  send('engine:state', { running: true, label: 'Building prefab in Unity' })
  const particle = rootName === 'Particle Conversions'
  const copyHint = particle ? 'Fix the Unity editor path in App Settings and convert again.' : 'Copy the ' + rootName + ' folder into your Unity project instead.'
  const headless = particle ? 'PorterParticleHeadless' : 'PorterHeadlessBuild'
  const proj = path.join(os.tmpdir(), particle ? 'porter_particle_build_project' : 'porter_blueprint_build_project')
  const log = path.join(proj, 'blueprint_build.log')
  const projRoot = path.join(proj, 'Assets', rootName)
  const verdictFile = path.join(proj, 'PorterBlueprintBuild.txt')
  const unity = args => runUnity(exe, ['-batchmode', '-quit', '-logFile', log].concat(args))
  const tail = () => {
    let text = ''
    try { text = fs.readFileSync(log, 'utf8') } catch (e) {}
    return text
  }
  try {
    fs.mkdirSync(proj, { recursive: true })
    if (!fs.existsSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'))) {
      send('engine:log', '\nUnity: creating the build project (first run only, this can take a minute)...\n')
      await unity(['-createProject', proj])
      if (stopped) return built
      if (!fs.existsSync(path.join(proj, 'ProjectSettings', 'ProjectVersion.txt'))) {
        send('engine:log', 'Unity could not create the build project, so the prefab was not built here. ' + copyHint + ' Unity log: ' + log + '\n')
        return built
      }
    }
    const scripts = unityScriptsDir()
    fs.mkdirSync(path.join(proj, 'Assets', 'Editor'), { recursive: true })
    fs.copyFileSync(path.join(scripts, headless + '.cs'), path.join(proj, 'Assets', 'Editor', headless + '.cs'))
    const dlls = particle ? null : await ensureScriptDlls()
    if (stopped) return built
    send('engine:state', { running: true, label: 'Building prefab in Unity' })
    const keep = new Set(particle ? ['Editor', 'Scripts', 'Shared'] : ['Editor', 'Scripts'])
    for (const row of made) keep.add(path.basename(row.dir))
    if (dlls) keep.add('Shared')
    let present = []
    try { present = fs.readdirSync(projRoot) } catch (e) {}
    for (const n of present) {
      if (!keep.has(n.replace(/\.meta$/i, ''))) fs.rmSync(path.join(projRoot, n), { recursive: true, force: true })
    }
    for (const n of keep) {
      if (dlls && n === 'Shared') continue
      syncTree(path.join(outDir, n), path.join(projRoot, n), dlls && (n === 'Editor' || n === 'Scripts') ? x => !DLL_COVERED.has(x.replace(/\.meta$/i, '')) : undefined)
    }
    if (dlls) {
      dropCoveredScripts(path.join(projRoot, 'Editor'))
      dropCoveredScripts(path.join(projRoot, 'Scripts'))
      installScriptDlls(dlls, path.join(projRoot, 'Shared'))
    }
    fs.rmSync(verdictFile, { force: true })
    send('engine:log', '\nUnity: building the prefab in a hidden project, no window opens. This takes a minute or two...\n')
    const res = await unity(['-projectPath', proj, '-executeMethod', headless + '.Run'])
    if (stopped) return built
    const lines = tail().split(/\r?\n/)
    for (const line of lines) {
      if (/^Porter:|^\[extractor\]|^Shader error in |^(REPORT|DIAG|DRAW|APPLIED|FIT|COMPARE|STREAMS|UNVERIFIED|LIGHT|DECAL|SPARK|SPIN|CHECK|NOT APPLIED|APPROX|DEFAULT|FACING|MISSING|SHAPE|STATE|UNSUPPORTED) /.test(line)) send('engine:log', line + '\n')
    }
    // What Unity measured on the built particle prefab is saved beside the report so Fix Assets can compare it with Unreal
    if (particle) {
      // Each prefab's measurements follow its own "Porter: saved" line; emitters in different effects can share a name
      const readback = readbackByFolder(lines)
      for (const row of made) {
        const readbackLines = readback.get(path.basename(row.dir))
        if (readbackLines) try { fs.writeFileSync(path.join(row.dir, row.name + '.unityreadback.txt'), readbackLines.join('\n') + '\n') } catch (e) {}
      }
    }
    if (!fs.existsSync(verdictFile)) {
      const errors = lines.filter(l => /error CS\d+/.test(l)).slice(0, 8)
      send('engine:log', 'Unity did not finish building the prefab' + (res.error ? ' (' + res.error + ')' : '') + '. ' + (particle ? 'Check the Unity log below and convert again.' : 'Copy the ' + rootName + ' folder into your Unity project instead and it builds there.') + ' Unity log: ' + log + '\n' + errors.map(l => l + '\n').join(''))
      return built
    }
    for (const line of fs.readFileSync(verdictFile, 'utf8').split(/\r?\n/)) {
      const bm = line.match(/^BUILT (.+)\.prefab$/)
      if (bm) built.add(bm[1].slice(bm[1].lastIndexOf('/') + 1))
      else if (line.trim()) send('engine:log', 'Unity: ' + line.trim() + '\n')
    }
    const prefabOnly = n => /\.(prefab|mat|asset|meta)$|_Tendril\.shader$/i.test(n)
    for (const row of made) {
      if (built.has(row.name)) syncTree(path.join(projRoot, path.basename(row.dir)), row.dir, prefabOnly)
    }
    // A folder's own .meta sits next to the folder, outside it. Nothing references a folder by its ID,
    // so leave those out (and remove ones an earlier build left) and keep only the .meta files inside the folders.
    for (const n of keep) {
      try { fs.rmSync(path.join(outDir, n + '.meta'), { force: true }) } catch (e) {}
    }
    const allBuilt = made.length > 0 && made.every(row => built.has(row.name))
    if (dlls) {
      installScriptDlls(dlls, path.join(outDir, 'Shared'))
      syncTree(path.join(projRoot, 'Scripts'), path.join(outDir, 'Shared'), x => /^PorterHeightFog\.shader(\.meta)?$/.test(x))
      dropCoveredScripts(path.join(outDir, 'Editor'))
      dropCoveredScripts(path.join(outDir, 'Scripts'))
      if (allBuilt) {
        for (const n of ['Editor', 'Scripts']) {
          fs.rmSync(path.join(outDir, n), { recursive: true, force: true })
          fs.rmSync(path.join(outDir, n + '.meta'), { force: true })
        }
        send('engine:log', 'Unity built ' + built.size + ' of ' + made.length + ' prefab(s). The converted folders hold the prefab, materials, shaders, textures, meshes and their .meta files. The Shared folder holds the precompiled Porter script library (the prefabs point at it) and the fog shader. Drag each converted folder and the Shared folder into your Unity project\'s Assets.\n')
        return built
      }
      syncTree(path.join(projRoot, 'Editor'), path.join(outDir, 'Editor'), x => /\.meta$/i.test(x) && !DLL_COVERED.has(x.replace(/\.meta$/i, '')))
      syncTree(path.join(projRoot, 'Scripts'), path.join(outDir, 'Scripts'), x => /\.meta$/i.test(x) && !DLL_COVERED.has(x.replace(/\.meta$/i, '')))
      send('engine:log', 'Unity built ' + built.size + ' of ' + made.length + ' prefab(s). Drag the converted folders and the Shared folder (the precompiled script library) into your Unity project; the prefabs that were not built finish building there.\n')
      return built
    }
    if (particle && allBuilt) {
      for (const n of ['Editor', 'Scripts']) {
        fs.rmSync(path.join(outDir, n), { recursive: true, force: true })
        fs.rmSync(path.join(outDir, n + '.meta'), { force: true })
      }
      syncTree(path.join(projRoot, 'Shared'), path.join(outDir, 'Shared'), x => /\.meta$/i.test(x))
      send('engine:log', 'Unity built ' + built.size + ' of ' + made.length + ' prefab(s). The converted folders hold the prefab, materials, shaders, textures, meshes and their .meta files, with no scripts. Drag each converted folder and the Shared folder into your Unity project\'s Assets.\n')
      return built
    }
    for (const n of particle ? ['Shared'] : ['Editor', 'Scripts']) {
      syncTree(path.join(projRoot, n), path.join(outDir, n), x => /\.meta$/i.test(x))
    }
    send('engine:log', 'Unity built ' + built.size + ' of ' + made.length + ' prefab(s). The prefab and its materials are saved in the ' + rootName + ' folder with their .meta files inside the folders.' + (particle && built.size < made.length ? ' The ones that were not built are listed above; no scripts were added to the folder.' : '') + '\n')
  } catch (e) {
    send('engine:log', 'The Unity build stopped: ' + (e && e.message ? e.message : e) + '\n')
  } finally {
    if (particle) stripParticleScripts(outDir)
  }
  return built
}

async function runPropQueue(paths, payload, flag, outDir, rootName) {
  const scripts = unityScriptsDir()
  let converted = 0
  let meshFailed = 0
  const made = []
  const kinds = []
  const queue = paths.slice()
  const followed = new Set(paths.map(x => x.split('.')[0].toLowerCase()))
  for (let i = 0; i < queue.length; i++) {
    if (stopped) break
    send('engine:log', '\n[' + (i + 1) + '/' + queue.length + '] ' + queue[i] + (i >= paths.length ? ' (linked from another Blueprint)' : '') + '\n')
    const args = ['--bridge', settings.bridge, flag, queue[i], '--out', outDir, '--scripts', scripts]
    if (payload.name && i === 0 && paths.length === 1) args.push('--name', payload.name)
    // Was this one converted before? The converter then updates that folder in place, so the files keep their Unity ids
    const guess = (payload.name && i === 0 && paths.length === 1) ? payload.name : queue[i].split('.')[0].split('/').pop()
    const existed = !!guess && fs.existsSync(path.join(outDir, guess))
    const startedAt = Date.now()
    const res = await runEngine(args)
    if (i < paths.length && /^note: .* holds no meshes or materials/m.test(res.output)) {
      for (const lm of res.output.matchAll(/^linked: (.+)$/gm)) {
        const ref = lm[1].trim()
        const pk = ref.split('.')[0].toLowerCase()
        if (!ref || followed.has(pk) || queue.length >= paths.length + 6) continue
        followed.add(pk)
        queue.push(ref.replace(/_C$/, ''))
      }
    }
    const nm = res.output.match(/wrote (.+?)\.(blueprint|propspec)\.json/)
    const isProp = !!nm && nm[2] === 'propspec'
    if (!nm) {
      const kind = classifyFailure(res.output)
      if (kind) kinds.push(kind)
      continue
    }
    const bdir = path.join(outDir, nm[1])
    const specFile = path.join(bdir, nm[1] + (isProp ? '.propspec.json' : '.blueprint.json'))
    if (!fs.existsSync(specFile)) continue
    converted++
    const row = { name: nm[1], shader: specFile, dir: bdir, kind: flag === '--particle-system' ? 'particles' : 'blueprint', missing: [], existed, startedAt }
    made.push(row)
    for (const mm of res.output.matchAll(/^note: no path for material (\S+),/gm)) {
      if (!row.missing.includes(mm[1])) row.missing.push(mm[1])
      send('engine:log', 'material not converted: ' + mm[1] + ' (the export has no path for it, so its shader could not be fetched)\n')
    }
    const refs = []
    for (const mm of res.output.matchAll(/^material: (.+)$/gm)) {
      const ref = mm[1].trim()
      if (ref && !refs.includes(ref)) refs.push(ref)
    }
    const skyRefs = []
    for (const mm of res.output.matchAll(/^skymaterial: (.+)$/gm)) skyRefs.push(mm[1].trim())
    const shadersDir = path.join(bdir, 'Shaders')
    fs.mkdirSync(shadersDir, { recursive: true })
    for (const ref of refs) {
      if (stopped) break
      const short = ref.slice(ref.lastIndexOf('/') + 1).split('.')[0]
      const isSkyShader = !isProp && (skyRefs.includes(ref) || /sky|sundandmoon|sunandmoon|moon|bakedclouds|cloud/i.test(short))
      // a shader left by an older version of the app is converted again, so fixes to the converter reach it
      const stamp = path.join(shadersDir, short, '.porter-version')
      if (!isSkyShader && fs.existsSync(path.join(shadersDir, short, short + '.shader')) && fs.existsSync(stamp) && fs.readFileSync(stamp, 'utf8') === appVer()) continue
      send('engine:log', '\nmaterial used by ' + nm[1] + ': ' + ref + '\n')
      // game-wide values (the _C_ ones) stay editable properties so the day cycle can animate them; a sky dome's material draws behind everything
      const margs = ['--bridge', settings.bridge, '--material', ref.replace(/\.\d+$/, '.' + short), '--out', shadersDir, '--cache', cacheDir]
      if (!isProp) margs.push('--expose-globals')
      if (skyRefs.includes(ref)) margs.push('--sky')
      if (flag === '--particle-system') margs.push('--no-gui')
      const mres = await runEngine(margs)
      if (/wrote (.+?)\.shader/.test(mres.output) && fs.existsSync(path.join(shadersDir, short))) fs.writeFileSync(stamp, appVer())
      if (!/wrote (.+?)\.shader/.test(mres.output)) {
        if (!row.missing.includes(short)) row.missing.push(short)
        const kind = classifyFailure(mres.output)
        if (kind) kinds.push(kind)
        const why = mres.output.split(/\r?\n/).filter(l => /^[A-Za-z]*(Error|Exception)\b|Error: /.test(l)).pop()
        send('engine:log', 'material not converted: ' + short + (why ? ' (' + why.trim().slice(0, 300) + ')' : '') + '\n')
      }
    }
    shareSharedScripts(outDir)
    if (flag === '--particle-system') separateParticleHelpers(outDir)
    else if (refs.length) installShaderGui(outDir)
    const sounds = []
    for (const mm of res.output.matchAll(/^sound: (.+)$/gm)) {
      const ref = mm[1].trim()
      if (ref && !sounds.includes(ref)) sounds.push(ref)
    }
    if (sounds.length && !stopped) {
      if (await startTypeServer()) {
        for (const ref of sounds) {
          if (stopped) break
          send('engine:log', '\nexporting sound used by ' + nm[1] + ': ' + ref + '\n')
          const r = await askExport('sound', packagePath(ref), path.join(bdir, 'Audio'))
          send('engine:log', r && r.ok ? 'sound exported: ' + r.file + '\n' : 'sound not exported: ' + ((r && r.error) || 'unknown error') + '\n')
        }
      } else {
        send('engine:log', '\nsounds were not exported because the file helper is not running\n')
      }
    }
    const meshes = []
    for (const mm of res.output.matchAll(/^mesh: (.+)$/gm)) {
      const ref = mm[1].trim()
      if (ref && !meshes.includes(ref)) meshes.push(ref)
    }
    const spanLocked = new Set()
    if (meshes.length && !stopped) {
      if (await startTypeServer()) {
        for (const ref of meshes) {
          if (stopped) break
          send('engine:log', '\nexporting mesh used by ' + nm[1] + ': ' + ref + '\n')
          const r = await askExport('modelexport', packagePath(ref), path.join(bdir, 'Meshes'))
          if (r && r.ok) {
            let file = r.file
            if (/\.glb$/i.test(file)) {
              applyMeshSpan(file, shadersDir, meshes.length, spanLocked, (s) => send('engine:log', s))
              try {
                const fbx = file.replace(/\.glb$/i, '.fbx')
                glbToFbx(file, fbx)
                fs.rmSync(file, { force: true })
                file = fbx
                const mi = lastInfo()
                send('engine:log', 'mesh data: vertex colours ' + (mi.colors ? 'kept' : 'not present in the export') + ', second UV set ' + (mi.uv2 ? 'kept' : 'not present in the export') + '\n')
                if (isProp) {
                  const note = reorderSpecSlots(specFile, ref, lastSlots())
                  if (note) send('engine:log', note + '\n')
                }
              } catch (err) {
                meshFailed++
                send('engine:log', 'fbx conversion FAILED for ' + ref.slice(ref.lastIndexOf('/') + 1).split('.')[0] + ', keeping the glb: ' + (err && err.message ? err.message : err) + '\nUnity cannot import a .glb, so this mesh will show as missing in Unity until the conversion works\n')
              }
            }
            send('engine:log', (/\.glb$/i.test(file) ? 'mesh exported as a .glb only, NOT usable in Unity: ' : 'mesh exported: ') + file + '\n')
          } else {
            meshFailed++
            send('engine:log', 'mesh not exported: ' + (r && r.error && /mapping|usmap/i.test(r.error) ? "the game's mapping file is not available (" + r.error + ")" : ((r && r.error) || 'unknown error')) + '\n')
          }
        }
      } else {
        send('engine:log', '\nmeshes were not exported because the file helper is not running\n')
      }
    }
  }
  let builtAll = false
  {
    const matsFailed = made.reduce((n, r) => n + (r.missing ? r.missing.length : 0), 0)
    if (made.length && (matsFailed || meshFailed)) send('engine:log', '\nPartly converted: ' + matsFailed + ' material' + (matsFailed === 1 ? '' : 's') + ' and ' + meshFailed + ' mesh' + (meshFailed === 1 ? '' : 'es') + ' could not be converted (reasons are in the log above).\n')
  }
  if (made.length && !stopped) {
    const built = await buildBlueprintPrefabs(made, outDir, rootName)
    for (const row of made) {
      row.built = built.has(row.name)
      const prefab = path.join(row.dir, row.name + '.prefab')
      if (row.built && fs.existsSync(prefab)) row.shader = prefab
    }
    builtAll = made.every(row => row.built)
  }
  busy = false
  send('engine:state', { running: false, label: '' })
  if (made.length && payload && payload.toUnity) mirrorToUnity(made, outDir, rootName === 'Particle Conversions' ? 'Particles' : 'Blueprints')
  if (made.length) send('convert:done', { shaders: made, total: queue.length, built: builtAll })
  send('engine:log', '\nfinished: ' + converted + ' of ' + queue.length + ' converted\n' + (converted ? (builtAll ? 'The prefab is built. Copy the ' + rootName + ' folder into your Unity project\'s Assets.\n' : (rootName === 'Particle Conversions' ? 'The prefab was not built, see the messages above. No scripts were added to the ' + rootName + ' folder.\n' : 'Copy the ' + rootName + ' folder into your Unity project\'s Assets. Unity builds the prefab by itself.\n')) : ''))
  if (!converted && !stopped) {
    const notice = noticeFor(kinds)
    if (notice) send('app:notice', notice)
  }
  return { ok: true, converted, total: paths.length }
}

ipcMain.handle('blueprint:convert', async (_e, payload) => {
  if (modeLocked('expBlueprint')) return lockedReply
  if (busy) return { ok: false, error: 'busy' }
  const paths = (payload.paths || []).map(m => m.trim()).filter(Boolean)
  if (!paths.length) return { ok: false, error: 'no blueprints' }
  const fail = await beginRun('Converting Blueprint')
  if (fail) return fail
  return runPropQueue(paths, payload, '--blueprint', blueprintsDir, 'Blueprint Conversions')
})

ipcMain.handle('engine:check', async (_e, payload) => {
  if (busy) return { ok: false, error: 'busy' }
  const paths = payload.paths || []
  if (!paths.length) return { ok: false, error: 'no files' }
  busy = true
  stopped = false
  send('engine:state', { running: true, label: 'Checking' })
  const args = ['--check-shader'].concat(paths)
  if (!payload.fix) args.push('--no-fix')
  else args.push('--fixed-out', fixedDir)
  if (!payload.useUnity) args.push('--no-unity')
  const checked = await runEngine(args)
  const fixedPaths = []
  for (const mm of checked.output.matchAll(/^fixed: (.+)$/gm)) {
    const f = mm[1].trim()
    if (f && fs.existsSync(f) && !fixedPaths.includes(f)) fixedPaths.push(f)
  }
  let fixLog = ''
  const flm = checked.output.match(/^fixlog: (.+)$/m)
  if (flm && fs.existsSync(flm[1].trim())) fixLog = flm[1].trim()
  busy = false
  send('engine:state', { running: false, label: '' })
  send('engine:log', '\ncheck finished\n' + (fixedPaths.length ? 'Fixed copies are in ' + fixedDir + '. Your originals were not changed.\n' : '') + (fixLog ? 'Fix log (send this file to get the converter fixed): ' + fixLog + '\n' : ''))
  if (fixedPaths.length && !stopped) {
    send('convert:done', {
      shaders: fixedPaths.map(f => ({ name: path.basename(f, '.shader'), shader: f, dir: path.dirname(f), kind: 'fixed' })),
      total: fixedPaths.length,
      fixLog
    })
  }
  return { ok: true, fixLog }
})

ipcMain.handle('engine:stop', () => {
  stopped = true
  if (current) current.kill()
  return true
})

ipcMain.handle('shaders:list', () => listShaders())


/* ---------- previews ---------- */
const previewDir = path.join(cacheDir, 'Preview')
const previewJobs = new Map()
const previewWins = new Set()
const PREVIEW_MAX = 8

function previewClass(c, p) {
  if (c) {
    if (/Texture/.test(c)) return 'texture'
    if (c === 'StaticMesh' || c === 'SkeletalMesh') return 'model'
    if (c === 'SoundWave') return 'sound'
    if (c === 'SoundCue') return 'soundcue'
    if (c === 'Material' || /^MaterialFunction/.test(c)) return 'material'
    return 'json'
  }
  const t = typeOf(p)
  if (t === 'Texture') return 'texture'
  if (t === 'Mesh') return 'model'
  if (t === 'Sound') return 'sound'
  if (t === 'Material' || t === 'MaterialFunction') return 'material'
  return 'json'
}

async function previewKindFor(p) {
  let c = typeCache.get(p) || ''
  if (!c && !typeServerDead) {
    try {
      const got = await askType(p)
      if (got && got !== '?') {
        c = got
        typeCache.set(p, c)
        typeCacheDirty = true
      }
    } catch (e) {}
  }
  return previewClass(c, p)
}

function walkFiles(dir, depth, out) {
  let list = []
  try { list = fs.readdirSync(dir, { withFileTypes: true }) } catch (e) { return out }
  for (const d of list) {
    const full = path.join(dir, d.name)
    if (d.isDirectory()) { if (depth < 4) walkFiles(full, depth + 1, out) } else out.push(full)
  }
  return out
}

async function walkFilesAsync(dir, depth, out) {
  let list = []
  try { list = await fs.promises.readdir(dir, { withFileTypes: true }) } catch (e) { return out }
  await Promise.all(list.map(async d => {
    const full = path.join(dir, d.name)
    if (d.isDirectory()) { if (depth < 4) await walkFilesAsync(full, depth + 1, out) } else out.push(full)
  }))
  return out
}

function pickPreviewFile(dir, kind) {
  const files = walkFiles(dir, 0, [])
  const order = {
    texture: ['.png'],
    thumb: ['.png'],
    banner: ['.png'],
    meshthumb: ['.mesh'],
    anim: ['.json'],
    model: ['.glb', '.gltf'],
    json: ['.json'],
    material: ['.json'],
    soundcue: ['.json'],
    sound: ['.ogg', '.wav', '.mp3', '.opus', '.flac']
  }[kind] || []
  for (const ext of order) {
    const hit = files.find(f => f.toLowerCase().endsWith(ext))
    if (hit) return hit
  }
  if (kind === 'sound' && files.length) return files[0]
  return ''
}

const pendingExports = new Map()
let interactiveExports = 0
const isThumbKind = k => k === 'thumb' || k === 'meshthumb' || k === 'banner'

async function previewExport(kind, p) {
  if (isThumbKind(kind)) {
    // icons wait while a viewer or an export is loading, so they never delay it
    while (interactiveExports > 0) await new Promise(r => setTimeout(r, 120))
    return previewExportInner(kind, p)
  }
  interactiveExports++
  try { return await previewExportInner(kind, p) } finally { interactiveExports-- }
}

async function previewExportInner(kind, p) {
  const stem = p.slice(p.lastIndexOf('/') + 1).split('.')[0].replace(/[^A-Za-z0-9_\-]/g, '_').slice(0, 60)
  // '#2' retires sounds and textures cached before their UEFN fixes; the stamp retires UEFN previews after Refresh
  const salt = (kind === 'sound' ? '#2' : kind === 'texture' || kind === 'thumb' ? '#3' : '') + (fileSource === 'uefn' && settings.uefnStamp ? '#' + settings.uefnStamp : '')
  const id = crypto.createHash('sha1').update(kind + (kind === 'banner' ? '#2048' : '') + salt + '\t' + p).digest('hex').slice(0, 10)
  const dir = path.join(previewDir, kind, id + '_' + stem)
  if (settings.previewCache !== false) {
    const hit = fs.existsSync(dir) ? pickPreviewFile(dir, kind) : ''
    if (hit) return { ok: true, kind, file: hit, cached: true }
  }
  // The same export may already be running (for example the Files tab asked again after you left a
  // folder and came back). Share that run: a second one would delete its folder and replace its
  // waiter, so the first request would never finish.
  const running = pendingExports.get(dir)
  if (running) return running
  const job = (async () => {
    try { fs.rmSync(dir, { recursive: true, force: true }) } catch (e) {}
    fs.mkdirSync(dir, { recursive: true })
    const r = await askExport(kind === 'material' ? 'matgraph' : kind === 'soundcue' ? 'json' : kind, p, dir)
    if (!r.ok) return { ok: false, kind, error: r.error || 'export failed' }
    let file = pickPreviewFile(dir, kind)
    if (!file && r.file && fs.existsSync(r.file)) file = r.file
    if (!file) return { ok: false, kind, error: 'the export finished but produced no ' + kind + ' file' }
    return { ok: true, kind, file }
  })()
  pendingExports.set(dir, job)
  try { return await job } finally { pendingExports.delete(dir) }
}

async function runPreviewJob(p, force) {
  const up = await startTypeServer()
  if (!up) return { ok: false, error: 'The built-in API is not running, so the game files cannot be read. Check the game archive folder under App Settings, then Installation.' }
  const kind = force || await previewKindFor(p)
  const first = await previewExport(kind, p)
  if (first.ok || kind === 'json') return first
  const fallback = await previewExport('json', p)
  if (fallback.ok) return Object.assign(fallback, { note: 'This asset could not be shown as a ' + kind + ' (' + first.error + '), so its properties are shown instead.' })
  return first
}

function openPreviewWindow(p, force) {
  nativeTheme.themeSource = 'dark'
  const name = p.slice(p.lastIndexOf('/') + 1).split('.')[0]
  const w = new BrowserWindow({
    width: 1100,
    height: 760,
    minWidth: 560,
    minHeight: 380,
    backgroundColor: '#0D0C12',
    autoHideMenuBar: true,
    title: 'Preview - ' + name,
    icon: path.join(__dirname, 'assets', 'icon.ico'),
    webPreferences: {
      preload: path.join(__dirname, 'preview-preload.js'),
      contextIsolation: true,
      nodeIntegration: false
    }
  })
  w.setMenu(null)
  const id = w.webContents.id
  previewWins.add(w)
  previewJobs.set(id, { name, path: p, promise: runPreviewJob(p, force).catch(e => ({ ok: false, error: String(e && e.message || e) })) })
  w.on('closed', () => { previewWins.delete(w); previewJobs.delete(id) })
  w.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  w.webContents.on('will-navigate', e => e.preventDefault())
  w.loadFile(path.join(__dirname, 'src', 'preview.html'), { query: { src: fileSource } })
}

const multi = { texture: null, sound: null, json: null, model: null, material: null, soundcue: null }
let multiSeq = 0
const MULTI_SPEC = {
  texture: { page: 'texture-viewer.html', title: 'Texture Viewer', size: { width: 1280, height: 720, minWidth: 560, minHeight: 380 } },
  sound: { page: 'sound-viewer.html', title: 'Sound Viewer', size: { width: 540, height: 96, minWidth: 360, minHeight: 96, maxHeight: 96, useContentSize: true } },
  model: { page: 'model-viewer.html', title: 'Model Viewer', size: { width: 1280, height: 720, minWidth: 700, minHeight: 420 } },
  json: { page: 'properties-viewer.html', title: 'Properties Viewer', size: { width: 1280, height: 720, minWidth: 560, minHeight: 380 } },
  material: { page: 'material-viewer.html', title: 'Material Viewer', size: { width: 1280, height: 720, minWidth: 700, minHeight: 420 } },
  soundcue: { page: 'soundcue-viewer.html', title: 'Sound Cue Viewer', size: { width: 1280, height: 720, minWidth: 700, minHeight: 420 } }
}

function linkCandidates(stem) {
  const base = packagePath(stem)
  const out = [base]
  const m = /^\/([^\/]+)\/(.+)$/.exec(base)
  if (m && !['Game', 'Engine', 'FortniteGame', 'Script'].includes(m[1])) {
    out.push('/FortniteGame/Plugins/GameFeatures/' + m[1] + '/Content/' + m[2])
    out.push('/FortniteGame/Plugins/' + m[1] + '/Content/' + m[2])
    out.push('/Engine/Plugins/' + m[1] + '/Content/' + m[2])
  }
  return out
}

function openMulti(kind, p, opts) {
  opts = opts || {}
  const name = opts.result ? String(opts.name || '') : (opts.name || p.slice(p.lastIndexOf('/') + 1)).split('.')[0]
  const id = 'j' + (++multiSeq)
  const index = opts.index != null ? opts.index : -1
  const run = opts.result
    ? Promise.resolve(opts.result)
    : opts.cands
    ? (async () => {
        let last = { ok: false, error: 'that file is not in the game archives' }
        for (const c of opts.cands) {
          const r = await runPreviewJob(c, kind)
          if (r && r.ok) return r
          last = r || last
        }
        return last
      })()
    : runPreviewJob(p, kind)
  const job = { id, name, path: p, index, promise: run.catch(e => ({ ok: false, error: String(e && e.message || e) })) }
  let m = multi[kind]
  if (m && m.win && !m.win.isDestroyed()) {
    if (opts.reset) {
      m.jobs.clear()
      m.order = []
      if (m.ready) m.win.webContents.send('pvm:reset')
    }
    m.jobs.set(id, job)
    m.order.push(id)
    if (m.ready) m.win.webContents.send('pvm:add', { id, name, path: p, index })
    if (m.win.isMinimized()) m.win.restore()
    m.win.show()
    m.win.focus()
    return
  }
  const spec = MULTI_SPEC[kind]
  nativeTheme.themeSource = 'dark'
  const w = new BrowserWindow(Object.assign({
    frame: false,
    show: false,
    backgroundColor: '#0D0C12',
    autoHideMenuBar: true,
    title: spec.title,
    icon: path.join(__dirname, 'assets', 'icon.ico'),
    webPreferences: {
      preload: path.join(__dirname, 'preview-preload.js'),
      contextIsolation: true,
      nodeIntegration: false
    }
  }, spec.size))
  w.setMenu(null)
  m = { win: w, jobs: new Map([[id, job]]), order: [id], ready: false }
  multi[kind] = m
  previewWins.add(w)
  w.once('ready-to-show', () => w.show())
  w.on('maximize', () => { if (!w.isDestroyed()) w.webContents.send('win:state', true) })
  w.on('unmaximize', () => { if (!w.isDestroyed()) w.webContents.send('win:state', false) })
  w.on('closed', () => { previewWins.delete(w); if (multi[kind] === m) multi[kind] = null })
  w.webContents.setWindowOpenHandler(() => ({ action: 'deny' }))
  w.webContents.on('will-navigate', e => e.preventDefault())
  w.loadFile(path.join(__dirname, 'src', spec.page), { query: { src: fileSource } })
}

function multiFor(e) {
  return Object.values(multi).find(m => m && m.win && !m.win.isDestroyed() && m.win.webContents.id === e.sender.id) || null
}

ipcMain.handle('pvm:init', e => {
  const m = multiFor(e)
  if (!m) return []
  m.ready = true
  return m.order.map(id => { const j = m.jobs.get(id); return { id, name: j.name, path: j.path, index: j.index } })
})

ipcMain.handle('pvm:open-props', (_e, raw) => {
  const t = String(raw || '').trim()
  if (!t) return false
  const cut = t.lastIndexOf('.')
  const tail = cut >= 0 ? t.slice(cut + 1) : ''
  const stem = cut >= 0 ? t.slice(0, cut) : t
  const index = /^\d+$/.test(tail) ? parseInt(tail, 10) : -1
  const cands = linkCandidates(stem)
  openMulti('json', cands[0], { name: stem.slice(stem.lastIndexOf('/') + 1), index, cands })
  return true
})

// A material function call node opens the function's own graph in a new tab of the material viewer
ipcMain.handle('pvm:open-material', (e, raw) => {
  if (!multiFor(e)) return false
  let t = String(raw || '').trim().replace(/\\/g, '/')
  if (!t || t.length > 600) return false
  const cut = t.lastIndexOf('.')
  if (cut > t.lastIndexOf('/')) t = t.slice(0, cut)
  if (!t.startsWith('/')) t = '/' + t
  const cands = linkCandidates(t)
  openMulti('material', cands[0], { name: t.slice(t.lastIndexOf('/') + 1), cands })
  return true
})

const FP_DIFFUSE = [
  ['Diffuse', 'D', 'Base Color', 'BaseColor', 'Concrete', 'Trunk_BaseColor', 'Diffuse Top', 'BaseColor_Trunk', 'CliffTexture', 'PM_Diffuse', '___Diffuse', 'Background Diffuse', 'BG Diffuse Texture'],
  ['Diffuse_Texture_2'], ['Diffuse_Texture_3'], ['Diffuse_Texture_4']
]
const FP_NORMAL = [
  ['Normals', 'N', 'Normal', 'NormalMap', 'ConcreteTextureNormal', 'Trunk_Normal', 'Normals Top', 'Normal_Trunk', 'CliffNormal', 'PM_Normals', '_Normal'],
  ['Normals_Texture_2'], ['Normals_Texture_3'], ['Normals_Texture_4']
]
const FP_SPECULAR = [
  ['SpecularMasks', 'S', 'SRM', 'S Mask', 'Specular Mask', 'SpecularMask', 'Concrete_SpecMask', 'Trunk_Specular', 'Specular Top', 'SMR_Trunk', 'Cliff Spec Texture', 'PM_SpecularMasks', '__PBR Masks'],
  ['SpecularMasks_2'], ['SpecularMasks_3'], ['SpecularMasks_4']
]
const FP_LAYER_SWITCHES = ['use 2 layers', 'use 3 layers', 'use 4 layers', 'use 5 layers', 'use 6 layers', 'use 7 layers', 'use 2 materials', 'use 3 materials', 'use 4 materials', 'use 5 materials', 'use 6 materials', 'use 7 materials', 'use_multiple_material_textures']

function objectPathOf(ref) {
  if (!ref) return ''
  let t = typeof ref === 'string' ? ref : (ref.ObjectPath || '')
  if (!t) return ''
  t = String(t).replace(/\.\d+$/, '').replace(/\\/g, '/')
  if (!t.startsWith('/')) t = '/' + t
  return packagePath(t)
}

function paramName(e) {
  return (e && e.ParameterInfo && e.ParameterInfo.Name) || (e && e.ParameterName) || ''
}

function sliceArray(text, key) {
  const k = text.indexOf('"' + key + '"')
  if (k < 0) return null
  const open = text.indexOf('[', k)
  if (open < 0) return null
  let depth = 0, inStr = false
  for (let i = open; i < text.length; i++) {
    const c = text[i]
    if (inStr) {
      if (c === '\\') i++
      else if (c === '"') inStr = false
      continue
    }
    if (c === '"') inStr = true
    else if (c === '[') depth++
    else if (c === ']') { depth--; if (depth === 0) { try { return JSON.parse(text.slice(open, i + 1)) } catch (e) { return null } } }
  }
  return null
}

async function jsonOf(pkgPath) {
  const r = await previewExport('json', pkgPath)
  if (!r.ok) return null
  try { return fs.readFileSync(r.file, 'utf8') } catch (e) { return null }
}

function mainExport(list, pkgPath) {
  const stem = pkgPath.slice(pkgPath.lastIndexOf('/') + 1).split('.')[0]
  const arr = Array.isArray(list) ? list : []
  return arr.find(x => x && x.Name === stem && x.Properties) || arr.find(x => x && /^Material/.test(x.Type || '') && x.Properties) || arr.find(x => x && x.Properties) || null
}

async function meshMaterialList(meshPath) {
  const text = await jsonOf(meshPath)
  if (!text) return []
  for (const key of ['StaticMaterials', 'SkeletalMaterials', 'Materials']) {
    const arr = sliceArray(text, key)
    if (arr && arr.length) {
      return arr.map(e => {
        const ref = e && (e.MaterialInterface || e.Material || e)
        return { slot: (e && (e.MaterialSlotName || e.ImportedMaterialSlotName)) || '', path: objectPathOf(ref) }
      })
    }
  }
  return []
}

async function describeMaterial(matPath) {
  const out = { textures: {}, useLayers: false, maxLayer: 0 }
  let cur = matPath
  const seen = new Set()
  for (let depth = 0; depth < 16 && cur && !seen.has(cur); depth++) {
    seen.add(cur)
    const text = await jsonOf(cur)
    if (!text) break
    let list
    try { list = JSON.parse(text) } catch (e) { break }
    const ex = mainExport(list, cur)
    if (!ex) break
    const props = ex.Properties || {}
    if (ex.Type === 'Material') {
      const ced = props.CachedExpressionData
      if (ced) {
        try {
          const infoSet = t => {
            const entry = t === 0 ? ced.RuntimeEntries : ced['RuntimeEntries[' + t + ']']
            return (entry && entry.ParameterInfoSet) || []
          }
          const vals = ced.TextureValues || []
          const n = infoSet(3)
          for (let i = 0; i < n.length && i < vals.length; i++) {
            const nm = n[i] && n[i].Name
            const tp = objectPathOf(vals[i])
            if (nm && tp && !(nm in out.textures)) out.textures[nm] = tp
          }
        } catch (e) {}
      }
      break
    }
    for (const e of props.TextureParameterValues || []) {
      const nm = paramName(e)
      const tp = objectPathOf(e.ParameterValue)
      if (nm && tp && !(nm in out.textures)) out.textures[nm] = tp
    }
    let level = null
    for (const sp of [props.StaticParametersRuntime, props.StaticParameters]) {
      if (!sp) continue
      const sw = sp.StaticSwitchParameters || []
      const on = n => sw.some(x => paramName(x).toLowerCase() === n && x.Value)
      if (sw.some(x => FP_LAYER_SWITCHES.includes(paramName(x).toLowerCase()) && x.Value)) out.useLayers = true
      let ml = 4
      if (on('use 2 materials') || on('use 2 layers')) ml = 2
      if (on('use 3 materials') || on('use 3 layers')) ml = 3
      if (on('use 4 materials') || on('use 4 layers')) ml = 4
      level = ml
    }
    if (level !== null) out.maxLayer = level
    cur = objectPathOf(props.Parent)
  }
  return out
}

function mapTextures(textures, table) {
  const slots = [null, null, null, null]
  for (const [name, tp] of Object.entries(textures)) {
    for (let l = 0; l < 4; l++) {
      if (!slots[l] && table[l].includes(name)) { slots[l] = tp; break }
    }
  }
  return slots
}

const matTexCache = new Map()
async function textureFile(tp) {
  if (!tp) return null
  if (matTexCache.has(tp)) return matTexCache.get(tp)
  const pr = previewExport('texture', tp).then(r => (r.ok ? r.file : null)).catch(() => null)
  matTexCache.set(tp, pr)
  return pr
}

async function resolveMeshMaterials(meshPath) {
  const slots = await meshMaterialList(meshPath)
  const out = []
  for (const s of slots) {
    const entry = { slot: s.slot, path: s.path || '', name: s.path ? s.path.slice(s.path.lastIndexOf('/') + 1).split('.')[0] : '', diffuse: [null, null, null, null], normal: [null, null, null, null], specular: [null, null, null, null], useLayers: false, maxLayer: 0 }
    if (s.path) {
      try {
        const d = await describeMaterial(s.path)
        entry.useLayers = d.useLayers
        entry.maxLayer = d.maxLayer
        const maps = { diffuse: mapTextures(d.textures, FP_DIFFUSE), normal: mapTextures(d.textures, FP_NORMAL), specular: mapTextures(d.textures, FP_SPECULAR) }
        for (const k of Object.keys(maps)) {
          for (let l = 0; l < 4; l++) entry[k][l] = await textureFile(maps[k][l])
        }
      } catch (e) {}
    }
    out.push(entry)
  }
  return out
}

ipcMain.handle('pvm:materials', async (e, id) => {
  const m = multiFor(e)
  const j = m && m.jobs.get(id)
  if (!j) return []
  try { return await resolveMeshMaterials(packagePath(j.path)) } catch (err) { return [] }
})

/* ---------- model viewer materials: convert with the engine, then translate the shader for WebGL ---------- */
const shaderJobs = new Map()
let shaderQueue = Promise.resolve()

function quietEngine(args) {
  return new Promise(resolve => {
    const { cmd, pre } = engineCommand()
    const env = Object.assign({}, process.env, { PYTHONUNBUFFERED: '1', PYTHONIOENCODING: 'utf-8' })
    let output = ''
    let child
    try { child = spawn(cmd, pre.concat(args), { env, windowsHide: true }) } catch (e) { return resolve(e.message) }
    easeOff(child)
    const timer = setTimeout(() => child.kill(), 180000)
    const onData = d => { output += d.toString('utf8') }
    child.stdout.on('data', onData)
    child.stderr.on('data', onData)
    child.on('error', e => { clearTimeout(timer); resolve(e.message) })
    child.on('close', () => { clearTimeout(timer); resolve(output) })
  })
}

function loadViewerShader(dir) {
  let made
  try { made = JSON.parse(fs.readFileSync(path.join(dir, 'made.json'), 'utf8')) } catch (e) { return null }
  const folder = path.join(dir, made.name)
  let source, manifest
  try {
    source = fs.readFileSync(path.join(folder, made.name + '.shader'), 'utf8')
    manifest = JSON.parse(fs.readFileSync(path.join(folder, made.name + '.textures.json'), 'utf8'))
  } catch (e) { return null }
  const r = cg2glsl.convert(source)
  if (!r.ok) return Object.assign({ approximate: !!manifest.approximate }, r)
  if (r.samplers.length > 16) return { ok: false, reason: 'it uses more than 16 textures' }
  const list = manifest.textureList || []
  r.approximate = !!manifest.approximate
  r.samplers = r.samplers.map(sampler => {
    const t = list.find(x => x.prop.replace(/_{2,}/g, '_u_') === sampler) || {}
    const file = t.name ? ['.png', '.jpg'].map(ext => path.join(folder, 'Textures', t.name + ext)).find(f => fs.existsSync(f)) : ''
    return { name: sampler, file: file || '', srgb: t.srgb === 1 || (t.srgb === -1 && !t.normal), normal: !!t.normal, nearest: !!t.nearest }
  })
  return r
}

async function viewerShader(matPath, wanted) {
  const id = crypto.createHash('sha1').update(app.getVersion() + '\t' + matPath).digest('hex').slice(0, 12)
  const dir = path.join(previewDir, 'shader', id)
  if (settings.previewCache !== false) {
    const hit = loadViewerShader(dir)
    if (hit) return hit
  }
  const run = shaderQueue.then(async () => {
    if (!wanted()) return { ok: false, reason: 'the viewer was closed' }
    if (!(await pingBridge())) {
      await ensureApi()
      if (!(await pingBridge())) return { ok: false, reason: 'the API is not running' }
    }
    try { fs.rmSync(dir, { recursive: true, force: true }) } catch (e) {}
    fs.mkdirSync(dir, { recursive: true })
    const output = await quietEngine(['--bridge', settings.bridge, '--material', matPath, '--out', dir, '--cache', path.join(previewDir, 'shader', '_cache'), '--no-gui'])
    const m = output.match(/wrote (.+?)\.shader/)
    if (!m) {
      const lines = output.trim().split('\n').filter(Boolean)
      return { ok: false, reason: 'it could not be converted: ' + (lines.pop() || 'no output').slice(0, 300), detail: lines.slice(-12).join('\n').slice(0, 1500) }
    }
    fs.writeFileSync(path.join(dir, 'made.json'), JSON.stringify({ name: m[1] }))
    const made = loadViewerShader(dir) || { ok: false, reason: 'the converted shader could not be read' }
    // textures that could not be read are tried again next time instead of staying cached
    if (output.includes('texture files not exported')) fs.rmSync(path.join(dir, 'made.json'), { force: true })
    return made
  })
  shaderQueue = run.catch(() => {})
  return run
}

ipcMain.handle('pvm:shader', async (e, matPath) => {
  if (!multiFor(e) || typeof matPath !== 'string' || !matPath.startsWith('/')) return { ok: false, reason: 'no material' }
  if (!shaderJobs.has(matPath)) {
    const sender = e.sender
    const job = viewerShader(matPath, () => !sender.isDestroyed())
      .catch(err => ({ ok: false, reason: String((err && err.message) || err) }))
      .finally(() => shaderJobs.delete(matPath))
    shaderJobs.set(matPath, job)
  }
  return shaderJobs.get(matPath)
})

ipcMain.handle('pvm:anims', async (_e, q) => {
  if (!fileIndex && fs.existsSync(pathsFile)) await ensureIndex()
  if (!fileIndex) return { results: [], total: 0 }
  const match = makeMatcher(q && q.query, false)
  const limit = Math.min(Number(q && q.limit) || 300, 1000)
  const results = []
  let total = 0
  for (const f of fileIndex) {
    const c = typeCache.get(f.p) || ''
    if (c ? catOf(c) !== 'Animation' || /BlendSpace|Blueprint|Pose/.test(c) : f.k !== 'Animation') continue
    if (match && !match(f.p, f.l)) continue
    total++
    if (results.length < limit) results.push({ p: f.p, n: f.p.slice(f.p.lastIndexOf('/') + 1).split('.')[0], c })
  }
  return { results, total }
})

ipcMain.handle('pvm:anim', async (_e, p) => {
  if (typeof p !== 'string' || !p.startsWith('/')) return { ok: false, error: 'no animation was chosen' }
  const up = await startTypeServer()
  if (!up) return { ok: false, error: 'The built-in API is not running, so the game files cannot be read.' }
  return previewExport('anim', p)
})

// Model Viewer: save the chosen animation as a .ueanim (UE Format) file, the file Blender's UE Format add-on takes by drag and drop
ipcMain.handle('pvm:anim-export', async (e, p) => {
  if (!multiFor(e) || typeof p !== 'string' || !p.startsWith('/')) return { ok: false, error: 'no animation was chosen' }
  const up = await startTypeServer()
  if (!up) return { ok: false, error: 'The built-in API is not running, so the game files cannot be read.' }
  let tmp = ''
  try {
    tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'fuc_ueanim_'))
    const r = await askExport('animexport', packagePath(p), tmp)
    if (!r || !r.ok) return { ok: false, error: (r && r.error) || 'The animation could not be exported.' }
    const files = fs.readdirSync(tmp).filter(f => /\.ueanim$/i.test(f)).sort()
    if (!files.length) return { ok: false, error: 'The export finished but produced no animation file.' }
    const owner = BrowserWindow.fromWebContents(e.sender)
    const outDir = path.join(exportDirNow(), EXPORT_DIRS.anim)
    fs.mkdirSync(outDir, { recursive: true })
    const sel = await dialog.showSaveDialog(owner, { defaultPath: path.join(outDir, files[0]), filters: [{ name: 'UE Format animation', extensions: ['ueanim'] }] })
    if (sel.canceled || !sel.filePath) return { ok: false, cancelled: true }
    fs.copyFileSync(path.join(tmp, files[0]), sel.filePath)
    // an animation with more than one sequence comes out as several files; the rest go next to the first
    const dir = path.dirname(sel.filePath)
    for (const extra of files.slice(1)) fs.copyFileSync(path.join(tmp, extra), path.join(dir, extra))
    return { ok: true, file: sel.filePath, count: files.length }
  } catch (err) {
    return { ok: false, error: String((err && err.message) || err) }
  } finally {
    if (tmp) try { fs.rmSync(tmp, { recursive: true, force: true }) } catch (err) {}
  }
})

ipcMain.handle('pvm:job', async (e, id) => {
  const m = multiFor(e)
  const j = m && m.jobs.get(id)
  if (!j) return { ok: false, error: 'This preview has no job.' }
  const r = await j.promise
  const out = Object.assign({ name: j.name, path: j.path, cls: typeCache.get(j.path) || '' }, r)
  if (r && r.note) out.note = String(r.note).replace(/, so its properties are shown instead\.$/, '.')
  return out
})

function previewAllowed(file) {
  if (typeof file !== 'string' || !file) return ''
  const abs = path.resolve(file)
  const base = path.resolve(previewDir) + path.sep
  const ok = process.platform === 'win32' ? abs.toLowerCase().startsWith(base.toLowerCase()) : abs.startsWith(base)
  return ok ? abs : ''
}

const thumbFailed = new Map()
const thumbFails = new Map()
function thumbFail(pp, error) {
  // a timeout or a stopped helper says nothing about the asset: try it again later
  if (error && /timed out|helper|cancel/i.test(error)) return
  const n = (thumbFails.get(pp) || 0) + 1
  thumbFails.set(pp, n)
  if (n >= 4) { thumbFailed.set(pp, Date.now() + 60000); thumbFails.delete(pp) }
}
function thumbBlocked(pp) {
  const t = thumbFailed.get(pp)
  if (!t) return false
  if (Date.now() < t) return true
  thumbFailed.delete(pp)
  return false
}
ipcMain.handle('files:thumb', async (_e, p) => {
  const pp = packagePath(p)
  if (!pp || thumbBlocked(pp)) return null
  try {
    const up = await startTypeServer()
    if (!up) return null
    const cls = typeCache.get(p) || typeCache.get(pp) || ''
    if (cls === 'StaticMesh' || cls === 'SkeletalMesh') {
      const m = await previewExport('meshthumb', pp)
      if (!m.ok) { thumbFail(pp, m.error); return null }
      const rgba = meshThumb.render(await fs.promises.readFile(m.file))
      if (!rgba) { thumbFail(pp); return null }
      const bgra = Buffer.alloc(rgba.length)
      for (let i = 0; i < rgba.length; i += 4) { bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = rgba[i + 3] }
      return nativeImage.createFromBitmap(bgra, { width: meshThumb.SIZE, height: meshThumb.SIZE }).toDataURL()
    }
    const r = await previewExport('thumb', pp)
    if (!r.ok) { thumbFail(pp, r.error); return null }
    return 'data:image/png;base64,' + (await fs.promises.readFile(r.file)).toString('base64')
  } catch (e) {
    thumbFail(pp)
    return null
  }
})

// Home cards: the app no longer fetches pictures from another service, so the cards keep their plain look
ipcMain.handle('news:images', async () => [])

let screenNotes = 0
function screenNote(msg) {
  if (screenNotes >= 40) return
  screenNotes++
  send('engine:log', '[loading screens] ' + msg + '\n')
}

async function gameScreens() {
  if (!fileIndex && fs.existsSync(pathsFile)) await ensureIndex()
  if (!fileIndex) { screenNote('the game file list is not built yet; open the Files tab once'); return [] }
  const items = []
  const loose = []
  for (const f of fileIndex) {
    if (!/\.uasset$/i.test(f.p)) continue
    const name = f.p.slice(f.p.lastIndexOf('/') + 1)
    if (/^LSID_/i.test(name)) { items.push(f.p); continue }
    if (!/\/loading[_ ]?screens?\//i.test(f.p)) continue
    if (!/^T_/i.test(name) || /icon|thumb|small|mask|logo|_n\.|normal|button|tip|hud|tutorial|map|poi|lobby/i.test(name)) continue
    loose.push(f.p)
  }
  screenNote(items.length + ' loading screen items and ' + loose.length + ' loose pictures found')
  const mix = a => {
    for (let i = a.length - 1; i > 0; i--) {
      const j = Math.floor(Math.random() * (i + 1));
      [a[i], a[j]] = [a[j], a[i]]
    }
    return a
  }
  return mix(items).slice(0, 500).concat(mix(loose).slice(0, 200))
}

const lsidTextures = new Map()

async function quietExport(kind, p) {
  while (interactiveExports > 0) await new Promise(r => setTimeout(r, 120))
  return previewExportInner(kind, p)
}

function texturePathFromRef(v) {
  let s = v
  if (v && typeof v === 'object') {
    const n = v.AssetPathName
    s = v.ObjectPath || (n && typeof n === 'object' ? n.Text || n.Name || '' : n) || v.ObjectName || ''
  }
  s = String(s || '').replace(/\\/g, '/').trim()
  const q = s.match(/'([^']+)'/)
  if (q && !s.includes('/')) s = q[1]
  if (!s || s === 'None') return ''
  const dot = s.lastIndexOf('.')
  if (dot > s.lastIndexOf('/')) s = s.slice(0, dot)
  if (!s.startsWith('/')) s = '/' + s
  if (s.startsWith('/Game/')) return '/FortniteGame/Content/' + s.slice(6)
  if (/^\/(FortniteGame|Engine)\//.test(s)) return s
  const m = s.match(/^\/([^/]+)\/(.+)$/)
  return m ? '/FortniteGame/Plugins/GameFeatures/' + m[1] + '/Content/' + m[2] : ''
}

function findTextureRef(props) {
  if (!props || typeof props !== 'object') return ''
  const direct = props.BackgroundImage
  if (direct) { const t = texturePathFromRef(direct); if (t) return t }
  let best = ''
  for (const k of Object.keys(props)) {
    if (!/background|loading|image|texture/i.test(k) || /preview|icon|small|thumb|mask/i.test(k)) continue
    const v = props[k]
    if (!v || typeof v !== 'object') continue
    const t = texturePathFromRef(v)
    if (t && /\/T_[^/]+$/i.test(t)) { best = t; break }
  }
  return best
}

async function loadingScreenTexture(p) {
  if (lsidTextures.has(p)) return lsidTextures.get(p)
  let tex = ''
  let why = ''
  try {
    const r = await quietExport('json', p)
    if (!r.ok) why = 'could not read it (' + r.error + ')'
    else {
      const data = JSON.parse(await fs.promises.readFile(r.file, 'utf8'))
      for (const e of Array.isArray(data) ? data : [data]) {
        tex = findTextureRef(e && e.Properties)
        if (tex) break
      }
      if (!tex) why = 'no picture reference found; its properties are: ' + Object.keys(((Array.isArray(data) ? data : [data]).find(e => e && e.Properties) || { Properties: {} }).Properties).slice(0, 12).join(', ')
    }
  } catch (e) { why = String(e && e.message || e) }
  if (!tex) screenNote(p.slice(p.lastIndexOf('/') + 1) + ': ' + why)
  lsidTextures.set(p, tex)
  return tex
}

// Real loading screens from a public Fortnite cosmetics API. Each item has a background picture and two smaller ones;
// the page checks the size and shape of every picture it downloads and skips the ones that are not wide loading screens.
const SCREEN_API = 'https://fortnite-api.com/v2/cosmetics/br/search/all?type=loadingscreen'
function mixed(a) {
  a = a.slice()
  for (let i = a.length - 1; i > 0; i--) {
    const j = Math.floor(Math.random() * (i + 1));
    [a[i], a[j]] = [a[j], a[i]]
  }
  return a
}
async function apiScreens() {
  const dir = path.join(root, 'cache', 'screens')
  const file = path.join(dir, 'loadingscreens-api.json')
  let saved = null
  let fresh = false
  try {
    saved = JSON.parse(await fs.promises.readFile(file, 'utf8'))
    fresh = Date.now() - (await fs.promises.stat(file)).mtimeMs < 24 * 3600 * 1000
  } catch (e) {}
  const usable = o => o && Array.isArray(o.bg) && Array.isArray(o.ft) && Array.isArray(o.ic) && o.bg.length + o.ft.length + o.ic.length > 0
  let lists = usable(saved) && fresh ? saved : null
  if (!lists) {
    try {
      const r = await fetch(SCREEN_API, { signal: AbortSignal.timeout(30000), headers: { 'User-Agent': 'FortniteUnityConverter' } })
      if (!r.ok) throw new Error('HTTP ' + r.status)
      const j = await r.json()
      const o = { bg: [], ft: [], ic: [] }
      const web = u => typeof u === 'string' && /^https:\/\//.test(u)
      for (const it of (j && j.data) || []) {
        const im = (it && it.images) || {}
        if (web(im.other && im.other.background)) o.bg.push(im.other.background)
        if (web(im.featured)) o.ft.push(im.featured)
        if (web(im.icon)) o.ic.push(im.icon)
      }
      if (!usable(o)) throw new Error('the answer had no pictures')
      await fs.promises.mkdir(dir, { recursive: true })
      await fs.promises.writeFile(file, JSON.stringify(o))
      lists = o
      screenNote('the picture list came from the API: ' + o.bg.length + ' loading screens')
    } catch (e) {
      lists = usable(saved) ? saved : null
      screenNote('could not get the picture list from the API (' + (e && e.message || e) + ')' + (lists ? '; using the saved list' : ''))
    }
  }
  if (!lists) return []
  return mixed(lists.bg).concat(mixed(lists.ft), mixed(lists.ic))
}

ipcMain.handle('home:screens', async () => {
  const web = await apiScreens().catch(() => [])
  if (web.length) return web.concat(fileIndex ? await gameScreens().catch(() => []) : [])
  return gameScreens()
})
// Only public web addresses: never this computer or anything on the local network
function publicHttps(u) {
  try {
    const x = new URL(u)
    if (x.protocol !== 'https:' || x.username || x.password) return false
    const h = x.hostname.toLowerCase().replace(/^\[|\]$/g, '')
    if (!h || h === 'localhost' || h.endsWith('.localhost') || h.endsWith('.local') || h.endsWith('.internal')) return false
    const ip = net.isIP(h)
    if (ip === 6) return false
    if (ip === 4) {
      const [a, b] = h.split('.').map(Number)
      if (a === 0 || a === 10 || a === 127 || (a === 169 && b === 254) || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 100 && b >= 64 && b <= 127)) return false
    }
    return true
  } catch (e) { return false }
}
ipcMain.handle('home:fetchimg', async (_e, u) => {
  if (typeof u !== 'string' || u.length > 2000 || !publicHttps(u)) return null
  try {
    const dir = path.join(root, 'cache', 'screens')
    const key = require('crypto').createHash('md5').update(u).digest('hex')
    const file = path.join(dir, key + '.img')
    const meta = file + '.type'
    try {
      const [mt, data] = await Promise.all([fs.promises.readFile(meta, 'utf8'), fs.promises.readFile(file)])
      return 'data:' + mt + ';base64,' + data.toString('base64')
    } catch (e) {}
    const r = await fetch(u, { signal: AbortSignal.timeout(30000) })
    if (!r.ok) return null
    const type = (r.headers.get('content-type') || 'image/png').split(';')[0]
    if (!/^image\//.test(type)) return null
    const buf = Buffer.from(await r.arrayBuffer())
    if (!buf.length || buf.length > 25 * 1024 * 1024) return null
    await fs.promises.mkdir(dir, { recursive: true })
    await Promise.all([fs.promises.writeFile(file, buf), fs.promises.writeFile(meta, type)])
    return 'data:' + type + ';base64,' + buf.toString('base64')
  } catch (e) { return null }
})
ipcMain.handle('home:screenimg', async (_e, p) => {
  let pp = packagePath(p)
  if (!pp) return null
  try {
    if (!(await startTypeServer())) return null
    if (/\/LSID_[^/]+$/i.test(pp)) {
      pp = await loadingScreenTexture(pp)
      if (!pp) return null
    }
    const r = await previewExport('banner', pp)
    if (!r.ok) { screenNote(pp.slice(pp.lastIndexOf('/') + 1) + ': picture export failed (' + r.error + ')'); return null }
    return 'data:image/png;base64,' + (await fs.promises.readFile(r.file)).toString('base64')
  } catch (e) { return null }
})

ipcMain.handle('preview:open', async (_e, payload) => {
  const paths = Array.from(new Set(((payload && payload.paths) || []).map(packagePath).filter(Boolean)))
  if (!paths.length) return { ok: false, error: 'no paths' }
  const force = payload && ['json', 'texture', 'model', 'sound', 'material', 'soundcue'].includes(payload.kind) ? payload.kind : ''
  let firstModel = true
  for (const p of paths.slice(0, PREVIEW_MAX)) {
    const kind = force || await previewKindFor(p)
    if (kind === 'model') { openMulti(kind, p, { reset: firstModel }); firstModel = false }
    else if (kind === 'texture' || kind === 'sound' || kind === 'json' || kind === 'material' || kind === 'soundcue') openMulti(kind, p)
    else openPreviewWindow(p, kind)
  }
  return { ok: true, opened: Math.min(paths.length, PREVIEW_MAX), total: paths.length }
})

async function baseMaterialOf(p) {
  let cur = p
  const seen = new Set()
  for (let depth = 0; depth < 16 && cur && !seen.has(cur); depth++) {
    seen.add(cur)
    const text = await jsonOf(cur)
    if (!text) return ''
    let list
    try { list = JSON.parse(text) } catch (e) { return '' }
    const ex = mainExport(list, cur)
    if (!ex) return ''
    if (ex.Type === 'Material') return cur
    cur = objectPathOf((ex.Properties || {}).Parent)
  }
  return ''
}

ipcMain.handle('preview:material-tree', async (_e, raw) => {
  const p = packagePath(String(raw || ''))
  if (!p) return { ok: false, error: 'No file selected' }
  const up = await startTypeServer()
  if (!up) return { ok: false, error: 'The built-in API is not running, so the game files cannot be read' }
  const base = await baseMaterialOf(p)
  if (!base) return { ok: false, error: 'Could not find the parent material of this instance' }
  openMulti('material', base, { name: base.slice(base.lastIndexOf('/') + 1).split('.')[0] })
  return { ok: true, base }
})

// The material viewer's texture nodes ask for a small picture of their texture
ipcMain.handle('pvm:thumb', async (e, p) => {
  if (!multiFor(e)) return null
  const pp = packagePath(String(p || '').replace(/\.\d+$/, ''))
  if (!pp || thumbBlocked(pp)) return null
  try {
    const r = await previewExport('thumb', pp)
    if (!r.ok) { thumbFail(pp, r.error); return null }
    return 'data:image/png;base64,' + (await fs.promises.readFile(r.file)).toString('base64')
  } catch (err) { thumbFail(pp); return null }
})

ipcMain.handle('pv:job', async e => {
  const j = previewJobs.get(e.sender.id)
  if (!j) return { ok: false, error: 'This preview has no job.' }
  const r = await j.promise
  return Object.assign({ name: j.name, path: j.path }, r)
})

ipcMain.handle('pv:read', async (_e, file) => {
  const abs = previewAllowed(file)
  if (!abs) return null
  return fs.promises.readFile(abs).catch(() => null)
})

ipcMain.handle('pv:save', async (e, file) => {
  const abs = previewAllowed(file)
  if (!abs) return { ok: false }
  const owner = BrowserWindow.fromWebContents(e.sender)
  const r = await dialog.showSaveDialog(owner, { defaultPath: path.join(exportDirNow(), path.basename(abs)) })
  if (r.canceled || !r.filePath) return { ok: false }
  try { fs.copyFileSync(abs, r.filePath); return { ok: true, file: r.filePath } } catch (err) { return { ok: false } }
})

// The file list entry an asset reference points to. References come with or without the leading slash, with an
// object number or name on the end, and in any letter case
const lowerDirs = new WeakMap()
function findAsset(ref, dirs) {
  let t = String(ref || '').trim().replace(/\\/g, '/')
  const quoted = /'([^']+)'$/.exec(t)
  if (quoted) t = quoted[1]
  const dot = t.indexOf('.', t.lastIndexOf('/') + 1)
  if (dot >= 0) t = t.slice(0, dot)
  if (!t || !dirs) return ''
  if (!t.startsWith('/')) t = '/' + t
  let low = lowerDirs.get(dirs)
  if (!low) {
    low = new Map()
    for (const d of dirs.keys()) low.set(d.toLowerCase(), d)
    lowerDirs.set(dirs, low)
  }
  const stem = packagePath(t)
  const name = stem.slice(stem.lastIndexOf('/') + 1).toLowerCase()
  const fileIn = dir => dirs.get(dir).files.find(n => n.split('.')[0].toLowerCase() === name)
  for (const c of linkCandidates(stem)) {
    const dir = low.get(c.slice(0, c.lastIndexOf('/')).toLowerCase())
    if (dir === undefined) continue
    const hit = fileIn(dir)
    if (hit) return dir + '/' + hit
  }
  // The folder is mounted under another name (plugins, the UEFN folder): take the file of that name whose
  // folders end the same way, and only when one is clearly the closest
  const want = stem.toLowerCase().split('/').slice(1, -1).filter(p => p !== 'content')
  let best = '', score = 0, tied = false
  for (const dir of dirs.keys()) {
    const hit = fileIn(dir)
    if (!hit) continue
    const have = dir.toLowerCase().split('/').slice(1).filter(p => p !== 'content')
    let n = 0
    while (n < want.length && n < have.length && want[want.length - 1 - n] === have[have.length - 1 - n]) n++
    if (n > score) { best = dir + '/' + hit; score = n; tied = false }
    else if (n === score && n) tied = true
  }
  return tied ? '' : best
}

ipcMain.handle('pv:goto', async (_e, ref) => {
  if (!fileDirs) await ensureIndex()
  let source = fileSource
  let hit = findAsset(ref, fileDirs)
  if (!hit) {
    // The viewer may have been opened from the other Files tab
    if (fileSource === 'uefn') {
      if (gameHold) hit = findAsset(ref, gameHold.fileDirs)
      source = 'game'
    } else if (uefnScan) {
      const lines = uefnScan.items.map(it => '/' + uefnScan.folderName + '/' + it.rel.replace(/\\/g, '/'))
      hit = findAsset(ref, await buildDirs(lines, null))
      source = 'uefn'
    }
  }
  if (!hit) {
    send('engine:log', '[files] could not find this asset in the file list: ' + String(ref || '') + '\n')
    return false
  }
  send('files:goto', { path: hit, source })
  if (win && !win.isDestroyed()) {
    if (win.isMinimized()) win.restore()
    win.show()
    win.focus()
  }
  return true
})

ipcMain.handle('pvm:open-json', (_e, name, json) => {
  const label = String(name || 'Properties')
  const dir = path.join(previewDir, 'inline')
  fs.mkdirSync(dir, { recursive: true })
  const file = path.join(dir, 'p' + (++multiSeq) + '.json')
  fs.writeFileSync(file, String(json == null ? '' : json))
  openMulti('json', file, { name: label, result: { ok: true, kind: 'json', file } })
  return true
})

ipcMain.handle('pv:reveal', (_e, file) => {
  const abs = previewAllowed(file)
  if (abs) shell.showItemInFolder(abs)
  return !!abs
})

async function dirSize(dir) {
  const files = await walkFilesAsync(dir, 0, [])
  const sizes = await Promise.all(files.map(f => fs.promises.stat(f).then(x => x.size, () => 0)))
  return sizes.reduce((a, b) => a + b, 0)
}

ipcMain.handle('preview:cacheSize', () => dirSize(previewDir))

ipcMain.handle('cache:convSize', () => dirSize(cacheDir))

ipcMain.handle('cache:convClear', () => {
  if (busy) return { ok: false, error: 'busy' }
  try {
    fs.mkdirSync(cacheDir, { recursive: true })
    for (const name of fs.readdirSync(cacheDir)) fs.rmSync(path.join(cacheDir, name), { recursive: true, force: true })
  } catch (e) { return { ok: false } }
  return { ok: true }
})

ipcMain.handle('preview:clearCache', () => {
  try { fs.rmSync(previewDir, { recursive: true, force: true }) } catch (e) { return { ok: false } }
  return { ok: true }
})

// Export to Unity: everything goes into <Unity project>/Assets/Fortnite Unity Converter, sorted into folders
const UNITY_FOLDER = 'Fortnite Unity Converter'
const UNITY_DIRS = { texture: 'Textures', sound: 'Sounds', model: 'Models' }
function unityFolderNow() {
  const proj = String(settings.unityProject || '').trim()
  if (!proj || !fs.existsSync(path.join(proj, 'Assets'))) return ''
  const dir = path.join(proj, 'Assets', UNITY_FOLDER)
  fs.mkdirSync(dir, { recursive: true })
  return dir
}

// Copy finished conversions (and the shared script folders next to them) into the Unity project
// Copies one converted shader folder without undoing work in the Unity project: an asset keeps the ID Unity already gave it
// (so materials made earlier still find it), an existing material is left alone, and the new material points at those IDs.
function copyShaderFolder(from, to) {
  const ids = new Map()
  const mats = []
  const kept = []
  const guidOf = f => (fs.readFileSync(f, 'utf8').match(/^guid: ([0-9a-f]{32})/m) || [])[1]
  const walk = (a, b) => {
    fs.mkdirSync(b, { recursive: true })
    for (const d of fs.readdirSync(a, { withFileTypes: true })) {
      const src = path.join(a, d.name)
      const dst = path.join(b, d.name)
      if (d.isDirectory()) walk(src, dst)
      else if (/\.mat(\.meta)?$/i.test(d.name)) {
        if (!fs.existsSync(dst)) mats.push([src, dst])
        else if (/\.mat$/i.test(d.name)) kept.push(d.name)
      } else if (/\.meta$/i.test(d.name) && fs.existsSync(dst)) {
        const ours = guidOf(src)
        const theirs = guidOf(dst)
        if (ours && theirs && ours !== theirs) ids.set(ours, theirs)
      } else fs.copyFileSync(src, dst)
    }
  }
  walk(from, to)
  for (const [src, dst] of mats) {
    let text = fs.readFileSync(src, 'utf8')
    for (const [ours, theirs] of ids) text = text.split(ours).join(theirs)
    fs.writeFileSync(dst, text)
  }
  if (kept.length) send('engine:log', '\nKept your existing material in Unity: ' + kept.join(', ') + '. Delete it there and convert again to get a new one.\n')
}

function mirrorToUnity(rows, outRoot, sub) {
  try {
    const base = unityFolderNow()
    if (!base) {
      if (settings.unityProject) send('engine:log', '\nNot copied into Unity: the Unity Project in App Settings has no Assets folder (' + settings.unityProject + ')\n')
      return
    }
    const dest = path.join(base, sub)
    fs.mkdirSync(dest, { recursive: true })
    let n = 0
    for (const r of rows || []) {
      if (!r || !r.dir || !fs.existsSync(r.dir)) continue
      if (sub === 'Shaders') copyShaderFolder(r.dir, path.join(dest, path.basename(r.dir)))
      else fs.cpSync(r.dir, path.join(dest, path.basename(r.dir)), { recursive: true, force: true })
      n++
    }
    for (const extra of ['Shared', 'Editor']) {
      const src = path.join(outRoot, extra)
      if (n && fs.existsSync(src)) fs.cpSync(src, path.join(dest, extra), { recursive: true, force: true })
    }
    if (n) send('engine:log', '\nCopied ' + n + ' converted folder(s) into your Unity project: ' + dest + '\n')
  } catch (e) {
    send('engine:log', '\nCould not copy into the Unity project: ' + (e && e.message ? e.message : e) + '\n')
  }
}

const EXPORT_DIRS = { raw: 'Raw', json: 'JSON', texture: 'Textures', sound: 'Sounds', model: 'Models', anim: 'Animations' }
let exporting = false
let exportStop = false

function packagePath(p) {
  let t = String(p || '').trim().replace(/\\/g, '/').replace(/[\t\r\n]/g, ' ')
  if (t.startsWith('/Game/')) t = '/FortniteGame/Content/' + t.slice(6)
  else if (t.startsWith('/Engine/')) t = '/Engine/Content/' + t.slice(8)
  return t
}

function askExport(kind, p, out) {
  const key = kind + '\t' + p
  return new Promise(resolve => {
    if (!typeServer) {
      resolve({ ok: false, error: 'the helper is not running' })
      return
    }
    const timer = setTimeout(() => {
      exportWaiters.delete(key)
      resolve({ ok: false, error: 'timed out' })
    }, 5 * 60 * 1000)
    exportWaiters.set(key, r => {
      clearTimeout(timer)
      resolve(r)
    })
    try {
      typeServer.stdin.write('export\t' + kind + '\t' + p + '\t' + out + '\n')
    } catch (e) {
      exportWaiters.delete(key)
      clearTimeout(timer)
      resolve({ ok: false, error: 'the helper is not running' })
    }
  })
}

// Files-tab model exports come out of the helper as .glb. Turn them into .fbx (vertex colours and the second
// UV set are kept). Skeletal meshes (anything with a skin) stay .glb, because the FBX writer has no bones.
function modelToFbx(r) {
  try {
    const glb = r && r.file
    if (!glb || !/\.glb$/i.test(glb) || !fs.existsSync(glb)) return
    const buf = fs.readFileSync(glb)
    const jlen = buf.readUInt32LE(12)
    const json = JSON.parse(buf.slice(20, 20 + jlen).toString('utf8'))
    if (json.skins && json.skins.length) return
    const fbx = glb.replace(/\.glb$/i, '.fbx')
    glbToFbx(glb, fbx)
    fs.rmSync(glb, { force: true })
    r.file = fbx
    if (r.name) r.name = String(r.name).replace(/\.glb$/i, '.fbx')
  } catch (e) {
    // keep the .glb when the conversion fails
  }
}

ipcMain.handle('export:run', async (_e, payload) => {
  const kind = payload && payload.kind
  if (!EXPORT_DIRS[kind]) return { ok: false, error: 'kind' }
  if (exporting) return { ok: false, error: 'busy' }
  const paths = Array.from(new Set((payload.paths || []).map(packagePath).filter(Boolean)))
  if (!paths.length) return { ok: false, error: 'no paths' }
  exporting = true
  exportStop = false
  try {
    const up = await startTypeServer()
    if (!up) return { ok: false, error: 'no-helper' }
    const unityBase = payload.unity ? unityFolderNow() : ''
    if (payload.unity && !unityBase) return { ok: false, error: 'no-unity-project' }
    const base = unityBase || (payload.dir && typeof payload.dir === 'string' && path.isAbsolute(payload.dir) ? payload.dir : exportDirNow())
    // Custom folder: every file goes straight into the chosen folder.
    // Regular export: each file goes into the same folder path it has in the game files.
    const outFor = p => {
      if (unityBase) return path.join(base, UNITY_DIRS[kind] || EXPORT_DIRS[kind])
      if (payload.direct) return base
      const segs = p.split('/').filter(s => s && s !== '.' && s !== '..' && !/[<>:"|?*]/.test(s))
      segs.pop()
      return path.join(base, ...segs)
    }
    const dirs = []
    fs.mkdirSync(base, { recursive: true })
    const results = []
    for (let i = 0; i < paths.length; i++) {
      if (exportStop) break
      const out = outFor(paths[i])
      fs.mkdirSync(out, { recursive: true })
      send('export:progress', { kind, i: i + 1, n: paths.length, path: paths[i] })
      const r = await askExport(kind === 'model' ? 'modelexport' : kind === 'anim' ? 'animexport' : kind, paths[i], out)
      if (r && r.ok && kind === 'model') modelToFbx(r)
      if (r && r.ok) dirs.push(out)
      results.push(Object.assign({ path: paths[i] }, r))
      send('export:item', Object.assign({ kind, path: paths[i] }, r))
    }
    // Report the deepest folder that holds everything exported
    let shown = dirs.length ? dirs[0] : base
    for (const d of dirs) {
      const a = shown.split(path.sep), b = d.split(path.sep)
      let n = 0
      while (n < a.length && n < b.length && a[n].toLowerCase() === b[n].toLowerCase()) n++
      shown = a.slice(0, n).join(path.sep) || base
    }
    send('export:done', { kind, results, dir: shown })
    return { ok: true, results, dir: shown }
  } finally {
    exporting = false
  }
})

ipcMain.handle('export:stop', () => {
  exportStop = true
  const pending = Array.from(exportWaiters.values())
  exportWaiters.clear()
  pending.forEach(w => w({ ok: false, error: 'cancelled' }))
  return true
})

ipcMain.handle('export:dir', () => {
  fs.mkdirSync(exportDirNow(), { recursive: true })
  return exportDirNow()
})

ipcMain.handle('clipboard:read', () => clipboard.readText())

// Opening is for folders and ordinary files only; programs and scripts are never launched from the page
const NEVER_OPEN = /\.(exe|bat|cmd|com|msi|msix|msp|scr|pif|ps1|psm1|psd1|vbs|vbe|js|jse|wsf|wsh|hta|jar|lnk|url|reg|cpl|dll|appx|appinstaller|application|gadget|msc|inf|scf|sh)$/i
ipcMain.handle('shell:open', async (_e, target) => {
  if (typeof target !== 'string' || !target || target.length > 1000 || !path.isAbsolute(target)) return 'Invalid path'
  try {
    const st = await fs.promises.stat(target)
    if (!st.isDirectory() && NEVER_OPEN.test(target)) return 'That kind of file cannot be opened from here'
  } catch (e) { return 'Not found' }
  return shell.openPath(target)
})
const EXTERNAL_OK = ['https://github.com/Ajmd956/Fortnite-Unity-Converter', 'https://github.com/halfuwu', 'https://halfheart.dev', 'https://discord.gg/FortnitePorting']
ipcMain.handle('shell:external', (_e, url) => {
  if (typeof url !== 'string' || !EXTERNAL_OK.some(ok => url === ok || url.startsWith(ok + '/'))) return false
  shell.openExternal(url)
  return true
})

ipcMain.handle('shell:show', (_e, target) => {
  if (typeof target !== 'string' || !target || target.length > 1000 || !path.isAbsolute(target)) return false
  shell.showItemInFolder(target)
  return true
})

ipcMain.handle('dialog:files', async () => {
  const r = await dialog.showOpenDialog(win, {
    properties: ['openFile', 'multiSelections'],
    filters: [{ name: 'Shaders', extensions: ['shader'] }],
    defaultPath: conversionsDir
  })
  return r.canceled ? [] : r.filePaths
})


// ---- UEFN Files tab: a folder of loose uncooked files, sorted into shaders, particles, meshes, sounds and textures
function uefnPublic(r) {
  if (!r) return null
  return Object.assign({}, r, { items: r.items.map(it => Object.assign({}, it, { path: uefn.assetPath(r, it) })) })
}

ipcMain.handle('uefn:pick', async () => {
  const r = await dialog.showOpenDialog(win, { properties: ['openDirectory'], defaultPath: settings.uefnFolder || undefined })
  return r.canceled || !r.filePaths.length ? '' : r.filePaths[0]
})

ipcMain.handle('uefn:scan', async (_e, folder, fresh) => {
  folder = String(folder || settings.uefnFolder || '').trim()
  if (!folder || !fs.existsSync(folder) || !fs.statSync(folder).isDirectory()) return { ok: false, error: 'Pick a folder that exists first.' }
  try {
    const result = await uefn.scan(folder, (done, total) => send('uefn:progress', { done, total }))
    uefnScan = result
    // Niagara systems are told apart by name; a system that is named some other way is registered here so the converter accepts it
    for (const it of result.items) if (it.cls === 'NiagaraSystem') typeCache.set(uefn.assetPath(result, it), 'NiagaraSystem')
    settings = Object.assign({}, settings, { uefnFolder: result.folder, uefnRoots: result.roots, uefnPrefixes: result.otherRoots || [] })
    store.save(settingsFile, settings)
    // The helper reads the folder when it starts, so a different folder or project-name list means a restart on the next conversion
    const wanted = result.folder + '|' + result.roots.join(',') + '|' + (result.otherRoots || []).join(',')
    // Refresh reads everything again: the helper restarts and failed icons and old previews are retried
    if (fresh) {
      settings = Object.assign({}, settings, { uefnStamp: Date.now() })
      store.save(settingsFile, settings)
      thumbFailed.clear()
      thumbFails.clear()
    }
    if (typeServer && (fresh || wanted !== looseMounted)) {
      stopTypeServer()
      looseMounted = ''
    }
    if (fileSource === 'uefn') await applyUefnIndex()
    const v = result.version
    if (v && v.error) send('engine:log', '[uefn] package header of ' + v.file + ': ' + v.error + '\n')
    else if (v) send('engine:log', '[uefn] package header of ' + v.file + ': legacy ' + v.legacy + ', UE4 ' + v.ue4 + ', UE5 ' + v.ue5 + ', licensee ' + v.licensee + (v.ue4 === 0 && v.ue5 === 0 ? ' (no version stored, cooked)' : '') + '\n')
    send('engine:log', '[uefn] name tables read in ' + (result.nameTableFiles || 0) + ' files, plain-text fallback in ' + (result.textReadFiles || 0) + '. Opening a file is checked in the Console the next time the helper starts ([uefn-check]).\n')
    if ((result.textReadFiles || 0) > (result.nameTableFiles || 0)) send('engine:log', '[uefn] most files had no readable name table, so some are filed under the wrong type and a preview can open the wrong viewer.\n')
    // What the folder refers to but does not hold is saved as a list next to the app's other files
    let missing = null
    try {
      const rep = uefn.missingReport(result)
      const file = path.join(app.getPath('userData'), 'UEFN Missing References.txt')
      fs.writeFileSync(file, rep.text)
      missing = { unique: rep.unique, totals: rep.totals, file }
    } catch (e) {}
    return { ok: true, scan: uefnPublic(result), missing }
  } catch (e) {
    return { ok: false, error: 'The scan stopped: ' + e.message }
  }
})

// Rule-based diagnosis of a converted particle's report (no AI model): the findings are saved beside the report
ipcMain.handle('particle:diagnose', (_e, dir, question, notBefore, memory) => {
  if (typeof dir !== 'string' || !path.isAbsolute(dir) || !fs.existsSync(dir)) return { ok: false, error: 'The converted folder was not found.' }
  try { return diagnose.run(dir, typeof question === 'string' ? question.slice(0, 200) : '', Number.isFinite(notBefore) ? notBefore : 0, memory && typeof memory === 'object' ? memory : null) } catch (e) { return { ok: false, error: 'The diagnosis stopped: ' + e.message } }
})

// Fix Assets, Particles tab: the converted particles that hold a report, and a folder picker for one stored elsewhere
ipcMain.handle('particle:fix', async (_e, dir) => {
  if (busy) return { ok: false, error: 'Something else is running. Try again when it finishes.' }
  const found = diagnose.load(dir), exe = findUnityNow()
  if (!found) return { ok: false, error: 'No particle report. Convert this particle again.' }
  if (!exe) return { ok: false, error: 'Set the Unity Editor in App Settings first.' }
  const folder = path.dirname(found.file), base = path.basename(found.file).replace(/\.particlereport\.json$/i, '')
  const proj = path.join(os.tmpdir(), 'porter_particle_build_project'), rootName = 'Particle Conversions'
  if (!fs.existsSync(path.join(folder, base + '.prefab')) || !fs.existsSync(path.join(proj, 'ProjectSettings'))) return { ok: false, error: 'Convert this particle once first so its prefab exists.' }
  busy = true
  stopped = false
  send('engine:state', { running: true, label: 'Fixing particle' })
  try {
    const un = diagnose.unrealCompare(path.join(folder, base))
    if (!un.size) return { ok: false, error: 'The report holds no Unreal measurements to fix against.' }
    const rel = path.basename(folder)
    for (const n of ['Scripts', 'Shared']) syncTree(path.join(path.dirname(folder), n), path.join(proj, 'Assets', rootName, n))
    syncTree(folder, path.join(proj, 'Assets', rootName, rel))
    fs.mkdirSync(path.join(proj, 'Assets', 'Editor'), { recursive: true })
    fs.copyFileSync(path.join(unityScriptsDir(), 'PorterParticleFix.cs'), path.join(proj, 'Assets', 'Editor', 'PorterParticleFix.cs'))
    const rows = Array.from(un.values()).map(r => [r.name, r.t, r.alive, r.spread || '', r.size || ''].join('|'))
    fs.writeFileSync(path.join(proj, 'PorterFixTargets.txt'), ['Assets/' + rootName + '/' + rel + '/' + base + '.prefab'].concat(rows, diagnose.fixSettings(found.report)).join('\n'))
    const out = path.join(proj, 'PorterParticleFix.txt')
    fs.rmSync(out, { force: true })
    for (const ext of ['.prefab', '.prefab.meta']) fs.rmSync(path.join(folder, base + '_Fixed' + ext), { force: true })
    await runUnity(exe, ['-batchmode', '-quit', '-logFile', path.join(proj, 'particle_fix.log'), '-projectPath', proj, '-executeMethod', 'PorterParticleFix.Run'])
    if (!fs.existsSync(out)) return { ok: false, error: 'Unity did not finish. See ' + path.join(proj, 'particle_fix.log') }
    for (const ext of ['.prefab', '.prefab.meta']) {
      const made = path.join(proj, 'Assets', rootName, rel, base + '_Fixed' + ext)
      if (fs.existsSync(made)) fs.copyFileSync(made, path.join(folder, base + '_Fixed' + ext))
    }
    const engine = (found.report.emitters || []).length ? diagnose.describe(found.report) : ''
    const logFile = path.join(folder, base + '.fixlog.txt')
    const text = fs.readFileSync(out, 'utf8')
    fs.writeFileSync(logFile, text + '\nNEEDS A CONVERTER (ENGINE) CHANGE: what the report found at conversion time\n' + (typeof engine === 'string' ? engine : JSON.stringify(engine, null, 1)) + '\n')
    send('engine:log', '\n' + text + 'Fix log: ' + logFile + '\n')
    return { ok: true, logFile }
  } catch (e) {
    return { ok: false, error: 'The fix stopped: ' + e.message }
  } finally {
    busy = false
    send('engine:state', { running: false, label: '' })
  }
})
ipcMain.handle('particles:list', () => diagnose.list(particlesDir))
ipcMain.handle('particle:pick', async () => {
  const r = await dialog.showOpenDialog(win, { properties: ['openDirectory'], defaultPath: particlesDir })
  if (r.canceled || !r.filePaths.length) return { ok: false, canceled: true }
  const dir = r.filePaths[0]
  return diagnose.load(dir) ? { ok: true, dir } : { ok: false, error: 'No particle report in that folder. Pick a converted particle folder, or convert the particle again to make a report.' }
})

ipcMain.handle('uefn:last', () => (uefnScan ? { ok: true, scan: uefnPublic(uefnScan) } : { ok: false, folder: settings.uefnFolder || '' }))

ipcMain.handle('dialog:folder', async () => {
  const r = await dialog.showOpenDialog(win, {
    properties: ['openDirectory', 'multiSelections'],
    defaultPath: conversionsDir
  })
  return r.canceled ? [] : r.filePaths
})

ipcMain.handle('dialog:exportdir', async () => {
  const r = await dialog.showOpenDialog(win, { properties: ['openDirectory', 'createDirectory'], defaultPath: exportDirNow() })
  return r.canceled || !r.filePaths.length ? '' : r.filePaths[0]
})

ipcMain.handle('dialog:fnp', async () => {
  const r = await dialog.showOpenDialog(win, {
    properties: ['openFile'],
    filters: [{ name: 'FortnitePorting', extensions: ['exe'] }]
  })
  return r.canceled ? '' : r.filePaths[0]
})

ipcMain.handle('dialog:unityproject', async () => {
  const r = await dialog.showOpenDialog(win, { properties: ['openDirectory'], defaultPath: settings.unityProject || undefined })
  if (r.canceled || !r.filePaths[0]) return null
  const dir = r.filePaths[0]
  return { path: dir, valid: fs.existsSync(path.join(dir, 'Assets')) }
})

ipcMain.handle('dialog:unity', async () => {
  const r = await dialog.showOpenDialog(win, {
    properties: ['openFile'],
    filters: [{ name: 'Unity editor', extensions: ['exe'] }]
  })
  return r.canceled ? '' : r.filePaths[0]
})
