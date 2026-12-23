(function (root) {
  const REJECT = [
    [/_CameraDepthTexture|UNITY_SAMPLE_DEPTH|LinearEyeDepth|Linear01Depth/, 'it reads the scene depth'],
    [/UNITY_DECLARE|UNITY_SAMPLE/, 'it uses shared texture samplers'],
    [/\.Sample(?:Level|Grad|Bias)?\s*\(/, 'it uses texture objects'],
    [/ComputeScreenPos|IN\.screenPos|_ScreenParams/, 'it reads screen positions'],
    [/UNITY_MATRIX\w*|\bunity_(?!ObjectToWorld|WorldToObject)\w+|UnityObjectTo(?!WorldDir|WorldNormal)\w+|UnityWorldTo(?!ObjectDir)\w+/, 'it reads the camera or screen matrices'],
    [/\bmul\s*\(|float[234]x[234]/, 'it uses matrices'],
    [/WorldReflectionVector|tex2Dproj/, 'it uses reflections or projected textures'],
    [/IN\.pcol|IN\.pdp|_PorterDPSlot|_PorterParticle|PorterCurve|_PorterSun|_PorterMoon|_Atmo/, 'it is driven by particles or the sky'],
    [/\btexture\s*\(|\bSampler[A-Za-z]*\s*\(/, 'it uses texture objects']
  ]
  const RESERVED = ['input', 'output', 'sample', 'filter', 'common', 'active', 'smooth', 'flat', 'packed', 'shared', 'buffer', 'patch', 'resource', 'layout', 'sampler', 'precise', 'centroid', 'attribute', 'varying', 'coherent', 'volatile', 'restrict', 'union', 'enum', 'typedef', 'template', 'this', 'inline', 'noinline', 'public', 'static_', 'extern', 'external', 'interface', 'long', 'short', 'double', 'unsigned', 'namespace', 'using', 'goto', 'cast']

  const PRELUDE = `
float saturate(float x){return clamp(x,0.,1.);}
vec2 saturate(vec2 x){return clamp(x,0.,1.);}
vec3 saturate(vec3 x){return clamp(x,0.,1.);}
vec4 saturate(vec4 x){return clamp(x,0.,1.);}
float fmodU(float x,float y){return x-y*trunc(x/y);}
vec2 fmodU(vec2 x,vec2 y){return x-y*trunc(x/y);}
vec3 fmodU(vec3 x,vec3 y){return x-y*trunc(x/y);}
vec4 fmodU(vec4 x,vec4 y){return x-y*trunc(x/y);}
vec2 fmodU(vec2 x,float y){return x-y*trunc(x/y);}
vec3 fmodU(vec3 x,float y){return x-y*trunc(x/y);}
vec4 fmodU(vec4 x,float y){return x-y*trunc(x/y);}
float log10(float x){return log(x)*0.4342944819;}
vec2 log10(vec2 x){return log(x)*0.4342944819;}
vec3 log10(vec3 x){return log(x)*0.4342944819;}
vec4 log10(vec4 x){return log(x)*0.4342944819;}
float FPU_NZ(float b){return b+(1.-abs(sign(b)))*0.00001;}
vec2 FPU_NZ(vec2 b){return b+(1.-abs(sign(b)))*0.00001;}
vec3 FPU_NZ(vec3 b){return b+(1.-abs(sign(b)))*0.00001;}
vec4 FPU_NZ(vec4 b){return b+(1.-abs(sign(b)))*0.00001;}
vec4 tex2D(sampler2D s,vec2 uv){return texture(s,uv);}
vec4 tex2Dlod(sampler2D s,vec4 c){return textureLod(s,c.xy,c.w);}
vec4 tex2Dbias(sampler2D s,vec4 c){return texture(s,c.xy,c.w);}
vec4 tex2Dgrad(sampler2D s,vec2 uv,vec2 dx,vec2 dy){return textureGrad(s,uv,dx,dy);}
void clip(float x){if(x<0.)discard;}
`

  function stripComments(t) { return t.replace(/\/\*[\s\S]*?\*\//g, '').replace(/\/\/[^\n]*/g, '') }

  function parseProps(text) {
    const out = {}
    const m = text.match(/Properties\s*\{([\s\S]*?)\n\s*\}\s*\n\s*SubShader/)
    if (!m) return out
    for (const line of m[1].split('\n')) {
      const r = line.match(/^\s*(?:\[[^\]]*\]\s*)*(\w+)\s*\(\s*"[^"]*"\s*,\s*(Float|Range\s*\([^)]*\)|Color|Vector|Int|2D)\s*\)\s*=\s*(.+?)\s*$/)
      if (!r) continue
      const type = r[2].startsWith('Range') ? 'Float' : r[2]
      if (type === '2D') continue
      let v
      if (type === 'Float' || type === 'Int') v = [parseFloat(r[3])]
      else v = r[3].replace(/[()]/g, '').split(',').map(s => parseFloat(s))
      if (v.some(x => !isFinite(x))) continue
      out[r[1]] = { type, value: v, hdr: /\[HDR\]/.test(line) }
    }
    return out
  }

  function gammaToLinear(c) { return c <= 0.04045 ? c / 12.92 : c < 1 ? Math.pow((c + 0.055) / 1.055, 2.4) : Math.pow(c, 2.2) }

  function pullProgram(text) {
    const a = text.indexOf('CGPROGRAM'), b = text.indexOf('ENDCG')
    if (a < 0 || b < a) return null
    return text.slice(a + 'CGPROGRAM'.length, b)
  }

  function splitProgram(prog) {
    const lines = prog.split('\n')
    const keep = [], samplers = [], decls = []
    let depth = 0, skipping = null
    for (const raw of lines) {
      const line = raw
      const opens = (line.match(/\{/g) || []).length, closes = (line.match(/\}/g) || []).length
      if (skipping) {
        depth += opens - closes
        if (depth <= skipping.base && skipping.opened && (closes > 0)) skipping = null
        else if (opens > 0) skipping.opened = true
        continue
      }
      if (depth === 0) {
        if (/^\s*#(pragma|include)\b/.test(line)) continue
        if (/^\s*#define\s+FPU_NZ\b/.test(line)) continue
        let m
        if ((m = line.match(/^\s*sampler2D\s+(\w+)\s*;/))) { samplers.push(m[1]); continue }
        if ((m = line.match(/^\s*(float|float4)\s+(\w+)\s*;\s*$/))) { decls.push({ kind: m[1], name: m[2] }); continue }
        if (/^\s*struct\s+Input\b/.test(line) || /^\s*void\s+vert\s*\(/.test(line) || /^\s*half4\s+LightingUnlit\s*\(/.test(line)) {
          skipping = { base: 0, opened: opens > 0 }
          depth += opens - closes
          if (skipping.opened && depth <= 0 && closes > 0) skipping = null
          continue
        }
      }
      depth += opens - closes
      keep.push(line)
    }
    return { code: keep.join('\n'), samplers, decls }
  }

  function closing(s, open) {
    let d = 0
    for (let i = open; i < s.length; i++) {
      if (s[i] === '(' || s[i] === '[') d++
      else if (s[i] === ')' || s[i] === ']') { if (--d === 0) return i }
    }
    return -1
  }
  function topArgs(s) {
    const out = []
    let d = 0, last = 0
    for (let i = 0; i < s.length; i++) {
      if (s[i] === '(' || s[i] === '[') d++
      else if (s[i] === ')' || s[i] === ']') d--
      else if (s[i] === ',' && d === 0) { out.push(s.slice(last, i)); last = i + 1 }
    }
    out.push(s.slice(last))
    return out
  }

  // The preview mesh is never moved, turned or scaled, so both object matrices only carry the model's origin.
  function objectMatrices(code) {
    const M = 'unity_(?:ObjectToWorld|WorldToObject)'
    code = code.replace(new RegExp('\\b(' + M + ')\\._m(\\d)(\\d)_m(\\d)(\\d)_m(\\d)(\\d)\\b', 'g'), (_, m, a, b, c, d, e, f) => 'float3(' + m + '[' + b + '][' + a + '], ' + m + '[' + d + '][' + c + '], ' + m + '[' + f + '][' + e + '])')
    code = code.replace(new RegExp('\\b(' + M + ')\\._m(\\d)(\\d)\\b', 'g'), '$1[$3][$2]')
    code = code.replace(new RegExp('\\(\\s*float3x3\\s*\\)\\s*(' + M + ')\\b', 'g'), 'mat3($1)')
    code = code.replace(/\bUnityObjectToWorld(?:Dir|Normal)\s*\(|\bUnityWorldToObjectDir\s*\(/g, 'normalize(')
    let from = 0
    for (;;) {
      const m = /\bmul\s*\(/g
      m.lastIndex = from
      const hit = m.exec(code)
      if (!hit) return code
      const open = hit.index + hit[0].length - 1, end = closing(code, open)
      const args = end < 0 ? [] : topArgs(code.slice(open + 1, end))
      if (args.length === 2 && args.some(a => new RegExp(M).test(a))) {
        code = code.slice(0, hit.index) + '((' + args[0] + ') * (' + args[1] + '))' + code.slice(end + 1)
        from = hit.index
      } else from = open
    }
  }

  // HLSL turns whole numbers into floats by itself and GLSL does not. Loop headers, int declarations and indexes keep theirs.
  function intsToFloats(code) {
    const num = /(?<![\w.]|[eE][+-])(\d+)(?![\w.])/g
    const ints = new Set()
    code.replace(/\b(?:int|uint)\s+([A-Za-z_]\w*)/g, (_, n) => ints.add(n))
    return code.split('\n').map(l => {
      if (/^\s*#/.test(l)) return l
      const kept = []
      const hold = s => { kept.push(s); return '\u0001' + String.fromCharCode(65 + kept.length - 1) + '\u0001' }
      let at
      while ((at = l.search(/\bfor\s*\(/)) >= 0) {
        const open = l.indexOf('(', at), end = closing(l, open)
        if (end < 0) return l
        const head = l.slice(at, end + 1)
        l = l.slice(0, at) + hold(head) + l.slice(end + 1)
      }
      l = l.replace(/\b(?:const\s+)?(?:int|uint)\s+[A-Za-z_]\w*\s*=[^;]*;/g, hold)
      l = l.replace(/\[\s*\d+\s*\]/g, hold)
      for (const n of ints) l = l.replace(new RegExp('(?<![\\w.])' + n + '\\s*(?:[<>]=?|[=!]=|[-+*/%]=?|=)\\s*-?\\d+(?![\\w.])', 'g'), hold)
      l = l.replace(num, '$1.0')
      for (const n of ints) {
        // an int multiplied or divided with a float
        l = l.replace(new RegExp('([A-Za-z_][\\w.]*|\\d\\.\\d*|[)\\]])(\\s*[*/]\\s*)' + n + '(?![\\w.(])', 'g'), (all, left, op) => ints.has(left) ? all : left + op + 'float(' + n + ')')
        l = l.replace(new RegExp('(?<![\\w.])' + n + '(\\s*[*/]\\s*)(?=([A-Za-z_][\\w.]*|\\d\\.|\\())', 'g'), (all, op, right) => ints.has(right) ? all : 'float(' + n + ')' + op)
      }
      while (/\u0001/.test(l)) l = l.replace(/\u0001(.)\u0001/g, (_, c) => kept[c.charCodeAt(0) - 65])
      return l
    }).join('\n')
  }

  // GLSL does not allow overloading its own functions, so the mixed scalar and vector forms HLSL accepts get their own names.
  function hlslOverloads() {
    let out = ''
    const two = { hpow: 'pow', hmax: 'max', hmin: 'min', hstep: 'step' }
    const three = { hmix: 'mix', hclamp: 'clamp', hsmooth: 'smoothstep' }
    for (const n of Object.keys(two)) out += 'float ' + n + '(float a,float b){return ' + two[n] + '(a,b);}\n'
    for (const n of Object.keys(three)) out += 'float ' + n + '(float a,float b,float c){return ' + three[n] + '(a,b,c);}\n'
    for (const v of ['vec2', 'vec3', 'vec4']) {
      const forms = count => {
        const list = []
        for (let bits = 1; bits < (1 << count); bits++) list.push(Array.from({ length: count }, (_, i) => (bits >> i) & 1))
        return list
      }
      for (const [table, count] of [[two, 2], [three, 3]]) {
        for (const n of Object.keys(table)) {
          for (const f of forms(count)) {
            const params = f.map((isV, i) => (isV ? v : 'float') + ' ' + 'abc'[i]).join(',')
            const args = f.map((isV, i) => isV ? 'abc'[i] : v + '(' + 'abc'[i] + ')').join(',')
            out += v + ' ' + n + '(' + params + '){return ' + table[n] + '(' + args + ');}\n'
          }
        }
      }
    }
    return out
  }

  // GLSL ES only accepts constant expressions in a const initializer, and a call to one of the helper functions above is not one,
  // so a const local that calls a helper (the film curve's log10 does) loses its const. Globals keep theirs.
  function stripLocalConst(code) {
    let depth = 0
    return code.split('\n').map(line => {
      const out = depth > 0 ? line.replace(/^(\s*)const\s+(?=(?:float|int|vec[234]|bool)\b)/, '$1') : line
      depth += (line.match(/\{/g) || []).length - (line.match(/\}/g) || []).length
      return out
    }).join('\n')
  }

  function convert(shaderText, opts) {
    opts = opts || {}
    const full = stripComments(shaderText)
    const prog = pullProgram(full)
    if (!prog) return { ok: false, reason: 'the shader has no program' }
    const props = parseProps(full)
    const surfStd = /void\s+surf\s*\(\s*Input\s+IN\s*,\s*inout\s+SurfaceOutputStandard\s+o\s*\)/.test(prog)
    const surfLit = /void\s+surf\s*\(\s*Input\s+IN\s*,\s*inout\s+SurfaceOutput\s+o\s*\)/.test(prog)
    if (!surfStd && !surfLit) return { ok: false, reason: 'the shader has no surface function' }
    const sp = splitProgram(prog)
    sp.code = objectMatrices(sp.code)
    for (const [re, why] of REJECT) if (re.test(sp.code)) return { ok: false, reason: why }

    let blend = 'opaque'
    if (/alphatest:_Cutoff/.test(prog)) blend = 'masked'
    else if (/Blend\s+One\s+One\b/.test(full)) blend = 'additive'
    else if (/Blend\s+DestColor\s+Zero/.test(full)) blend = 'modulate'
    else if (/Blend\s+SrcAlpha\s+OneMinusSrcAlpha/.test(full)) blend = 'translucent'
    else if (/Blend\s+One\s+OneMinusSrcAlpha/.test(full)) blend = 'premultiplied'
    const cullProp = props._Cull
    const twoSided = !!(cullProp && cullProp.value[0] === 0) || /Cull\s+Off/.test(full)

    const uniforms = []
    let decl = ''
    const seen = new Set()
    for (const d of sp.decls) {
      if (seen.has(d.name) || d.name === '_Time') continue
      seen.add(d.name)
      const size = d.kind === 'float' ? 1 : 4
      const p = props[d.name]
      let value = size === 1 ? [0] : [0, 0, 0, 0]
      let color = false
      if (p) {
        value = p.value.slice(0, size)
        while (value.length < size) value.push(0)
        color = p.type === 'Color'
        if (color) value = [gammaToLinear(value[0]), gammaToLinear(value[1]), gammaToLinear(value[2]), value[3]]
      }
      uniforms.push({ name: d.name, size, value })
      decl += 'uniform ' + (size === 1 ? 'float ' : 'vec4 ') + d.name + ';\n'
    }
    let cutoff = 0.5
    if (props._Cutoff) cutoff = props._Cutoff.value[0]
    for (const s of sp.samplers) decl += 'uniform sampler2D ' + s + ';\n'

    let code = sp.code
    code = code.replace(/\bstatic\s+const\b/g, 'const').replace(/\bstatic\b/g, '')
    code = code.replace(/\b(?:float|half|fixed)([234])\b/g, 'vec$1').replace(/\b(?:half|fixed)\b/g, 'float')
    code = code.replace(/\blerp\b/g, 'mix').replace(/\bfrac\b/g, 'fract').replace(/\brsqrt\b/g, 'inversesqrt')
      .replace(/\batan2\b/g, 'atan').replace(/\bddx\b/g, 'dFdx').replace(/\bddy\b/g, 'dFdy').replace(/\bfmod\b/g, 'fmodU')
    for (const w of RESERVED) code = code.replace(new RegExp('(?<![\\w.])' + w + '\\b(?!\\s*\\()', 'g'), w + '_g')
    code = code.replace(/\(\s*(float|int|vec[234])\s*\)\s*([A-Za-z_][\w.]*|\d+(?:\.\d+)?)(?![\w.]|\s*[(\[])/g, '$1($2)')
    code = intsToFloats(code)
    code = stripLocalConst(code)
    const names = { pow: 'hpow', max: 'hmax', min: 'hmin', step: 'hstep', mix: 'hmix', clamp: 'hclamp', smoothstep: 'hsmooth' }
    code = code.replace(/(?<![\w.])(pow|max|min|step|mix|clamp|smoothstep)(?=\s*\()/g, n => names[n])
    code = code.replace(/\b(vec[234])(\s+[A-Za-z_]\w*\s*=)(?!=)\s*([^;{}]+);/g, (all, type, lhs, rhs) => topArgs(rhs).length > 1 ? all : type + lhs + ' ' + type + '(' + rhs + ');')
    code = code.replace(/\bo\.(Albedo|Normal|Emission)(\s*)=(?!=)\s*([^;]+);/g, 'o.$1$2= vec3($3);')
    code = code.replace(/:\s*(?:COLOR|VFACE|SV_\w+|TEXCOORD\d*)\b/g, '')
    code = code.replace(/\bINTERNAL_DATA\b/g, '')

    const usesTime = /\b_Time\b/.test(code), usesSin = /\b_SinTime\b/.test(code), usesCos = /\b_CosTime\b/.test(code)
    const usesLight = /\b_LightColor0\b|\b_WorldSpaceLightPos0\b/.test(code)
    let head = '#version 300 es\nprecision highp float;\nprecision highp int;\nprecision highp sampler2D;\n'
    head += 'in vec3 fP;in vec3 fN;in vec3 fT;in vec2 fUV;in float fL;in vec2 fUV1;in vec4 fCol;\n'
    head += 'uniform vec3 uOrigin;mat4 unity_ObjectToWorld;mat4 unity_WorldToObject;\n'
    head += 'uniform vec3 uCam;uniform float uMirror;uniform vec4 _Time;uniform vec4 _SinTime;uniform vec4 _CosTime;\n'
    head += '#define _WorldSpaceCameraPos uCam\n'
    if (usesLight) head += 'const vec4 _LightColor0=vec4(1.,1.,1.,1.);const vec4 _WorldSpaceLightPos0=vec4(0.3,0.8,0.5,0.);\n'
    head += 'out vec4 FragColor;\n'
    head += 'struct Input{vec4 tc01;vec3 worldPos;vec3 viewDir;vec4 color;vec3 objPos;vec4 screenPos;vec3 worldNormal;float facing;};\n'
    head += 'struct SurfaceOutputStandard{vec3 Albedo;vec3 Normal;vec3 Emission;float Metallic;float Smoothness;float Occlusion;float Alpha;};\n'
    head += 'struct SurfaceOutput{vec3 Albedo;vec3 Normal;vec3 Emission;float Specular;float Gloss;float Alpha;};\n'
    head += 'vec3 gN;vec3 gT;vec3 gB;\n'
    head += 'vec3 WorldNormalVector(Input IN,vec3 n){return normalize(gT*n.x+gB*n.y+gN*n.z);}\n'
    head += 'vec3 UnpackNormal(vec4 p){vec2 n=p.xy*2.-1.;return vec3(n,sqrt(clamp(1.-dot(n,n),0.,1.)));}\n'
    head += PRELUDE
    head += hlslOverloads()
    head += decl

    const lighting = `
const float PI=3.14159265359;
float DistributionGGX(vec3 N,vec3 H,float r){float a=r*r;float a2=a*a;float nh=max(dot(N,H),0.);float nh2=nh*nh;float d=(nh2*(a2-1.)+1.);d=PI*d*d;return a2/d;}
float GeometrySchlickGGX(float nv,float r){float rr=r+1.;float k=(rr*rr)/8.;return nv/(nv*(1.-k)+k);}
float GeometrySmith(vec3 N,vec3 V,vec3 L,float r){return GeometrySchlickGGX(max(dot(N,V),0.),r)*GeometrySchlickGGX(max(dot(N,L),0.),r);}
vec3 fresnelSchlick(float c,vec3 F0){return F0+(1.-F0)*pow(clamp(1.-c,0.,1.),5.);}
`
    let main = 'void main(){\n'
    main += '  gN=normalize(fN);gT=normalize(fT);gT=normalize(gT-dot(gT,gN)*gN);gB=cross(gN,gT)*uMirror;\n'
    main += '  vec3 V=normalize(uCam-fP);\n'
    main += '  unity_ObjectToWorld=mat4(1.);unity_ObjectToWorld[3]=vec4(uOrigin,1.);unity_WorldToObject=mat4(1.);unity_WorldToObject[3]=vec4(-uOrigin,1.);\n'
    // Unity hands the view direction over in tangent space once a surface shader writes its normal
    const viewDir = /\bo\.Normal\s*=/.test(code) ? 'vec3(dot(V,gT),dot(V,gB),dot(V,gN))' : 'V'
    main += '  Input IN;IN.tc01=vec4(fUV.x,1.-fUV.y,fUV1.x,1.-fUV1.y);IN.worldPos=fP;IN.viewDir=' + viewDir + ';IN.color=fCol;IN.objPos=fP-uOrigin;IN.screenPos=vec4(0.);IN.worldNormal=gN;IN.facing=gl_FrontFacing?1.:-1.;\n'
    if (surfStd) {
      main += '  SurfaceOutputStandard o;o.Albedo=vec3(0.5);o.Normal=vec3(0.,0.,1.);o.Emission=vec3(0.);o.Metallic=0.;o.Smoothness=0.;o.Occlusion=1.;o.Alpha=1.;\n'
      main += '  surf(IN,o);\n'
    } else {
      main += '  SurfaceOutput o;o.Albedo=vec3(0.);o.Normal=vec3(0.,0.,1.);o.Emission=vec3(0.);o.Specular=0.;o.Gloss=0.;o.Alpha=1.;\n'
      main += '  surf(IN,o);\n'
    }
    if (blend === 'masked') main += '  if(o.Alpha<' + cutoff.toFixed(5) + ')discard;\n'
    main += '  vec3 N=normalize(gT*o.Normal.x+gB*o.Normal.y+gN*o.Normal.z);\n'
    if (surfStd) {
      main += '  vec3 albedo=max(o.Albedo,0.);float metallic=clamp(o.Metallic,0.,1.);float roughness=clamp(1.-o.Smoothness,.04,1.);\n'
      main += '  vec3 Vh=normalize(vec3(V.x,0.,V.z));vec3 cr=normalize(cross(Vh,vec3(0.,1.,0.)));vec3 cu=vec3(0.,1.,0.);\n'
      main += '  vec3 L1=normalize(Vh+cr*.8+cu*1.2);vec3 L2=normalize(Vh-cr*.5+cu*.3);vec3 H1=normalize(V+L1);\n'
      main += '  vec3 F0=mix(vec3(.04),albedo,metallic);\n'
      main += '  float NDF=DistributionGGX(N,H1,roughness);float G=GeometrySmith(N,V,L1,roughness);vec3 F=fresnelSchlick(max(dot(H1,V),0.),F0);\n'
      main += '  vec3 kD=(vec3(1.)-F)*(1.-metallic);\n'
      main += '  vec3 spec=(NDF*G*F)/(4.*max(dot(N,V),0.)*max(dot(N,L1),0.)+.0001);\n'
      main += '  vec3 Lo1=(kD*albedo/PI+spec)*vec3(2.5)*max(dot(N,L1),0.);vec3 Lo2=(albedo/PI)*vec3(.4)*max(dot(N,L2),0.);\n'
      main += '  vec3 c=vec3(.02)*albedo*o.Occlusion+Lo1+Lo2+max(o.Emission,0.);\n'
    } else {
      main += '  vec3 c=max(o.Emission,0.);\n'
    }
    main += surfStd ? '  c=c/(c+vec3(1.));c=pow(c,vec3(1./2.2));\n' : '  c=pow(min(c,1.),vec3(1./2.2));\n'
    if (blend === 'opaque' || blend === 'masked' || blend === 'additive' || blend === 'modulate') main += '  FragColor=vec4(c,1.);\n'
    else main += '  FragColor=vec4(c,clamp(o.Alpha,0.,1.));\n'
    main += '}\n'

    const fs = head + lighting + code + '\n' + main
    return {
      ok: true,
      fs: fs.replace(/_{2,}/g, '_u_'),
      blend, twoSided, unlit: !surfStd, cutoff,
      samplers: sp.samplers.map(s => s.replace(/_{2,}/g, '_u_')),
      uniforms: uniforms.map(u => Object.assign(u, { name: u.name.replace(/_{2,}/g, '_u_') })),
      usesTime, usesSin, usesCos
    }
  }

  root.Cg2Glsl = { convert }
  if (typeof module !== 'undefined' && module.exports) module.exports = { convert }
})(typeof window !== 'undefined' ? window : globalThis)
