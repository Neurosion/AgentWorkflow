// Generates the C# ACP protocol types from the official Agent Client Protocol JSON schema.
//
//   node scripts/generate-acp-types.mjs
//
// Schema source (fetched once, committed next to this script as generate-acp-types.schema.json):
//   tag:    schema-v1.26.0 (latest release of agentclientprotocol/agent-client-protocol when fetched, 2026-10-19)
//   url:    https://github.com/agentclientprotocol/agent-client-protocol/releases/download/schema-v1.26.0/schema.json
//   sha256: 4bcd1d2051ff7ed379bd9b234fb9b09c5ab9245478698e9fab805bd9b52a33a6
//
// To move to a newer schema: download the new schema.json, replace the committed copy, update tag/url/sha256 above,
// rerun. The script refuses to run when the file hash differs from the pinned one.
//
// Only the types reachable from ROOTS are generated (what an orchestrating client needs); add a def name there to
// pull in more. Unions with a const discriminator become an abstract record plus one sealed record per variant and
// a generated converter; a variant without discriminator (ACP's default variant) is chosen when none matches.
// Unions that are not objects (e.g. RequestId) map to JsonElement.

import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const schemaPath = join(here, 'generate-acp-types.schema.json');
const outPath = join(here, '..', 'src', 'AgentWorkflow.Cli', 'Agents', 'Acp', 'Protocol', 'Generated', 'AcpTypes.g.cs');
const NAMESPACE = 'AgentWorkflow.Cli.Agents.Acp.Protocol';

const pinned = readFileSync(import.meta.filename, 'utf8').match(/^\/\/\s+sha256:\s+([0-9a-f]{64})/m)[1];
const raw = readFileSync(schemaPath);
const actual = createHash('sha256').update(raw).digest('hex');
if (actual !== pinned) throw new Error(`schema sha256 ${actual} does not match pinned ${pinned}`);
const defs = JSON.parse(raw.toString('utf8')).$defs;

const ROOTS = [
  'InitializeRequest', 'InitializeResponse',
  'AuthenticateRequest', 'AuthenticateResponse',
  'NewSessionRequest', 'NewSessionResponse',
  'PromptRequest', 'PromptResponse',
  'CancelNotification', 'SessionNotification',
  'RequestPermissionRequest', 'RequestPermissionResponse',
  'Error',
];

const pascal = s => s.replace(/^_+/, '').split(/[^A-Za-z0-9]+/).filter(Boolean).map(p => p[0].toUpperCase() + p.slice(1)).join('');
const refName = r => r.slice('#/$defs/'.length);
const PRIMS = { string: 'string', boolean: 'bool', number: 'double' };
const INTS = { int32: 'int', int64: 'long', uint16: 'ushort', uint32: 'uint', uint64: 'ulong' };
const intType = f => (f && INTS[f]) || 'long';

// Unwraps allOf:[ref] / anyOf:[ref,null] / type:[x,null] into { schema, nullable }.
function unwrap(s) {
  let nullable = false;
  for (;;) {
    if (s.allOf?.length === 1 && !s.properties) { s = s.allOf[0]; continue; }
    const alts = s.anyOf ?? s.oneOf;
    if (alts && alts.some(a => a.type === 'null') && !s.properties) {
      const rest = alts.filter(a => a.type !== 'null');
      if (rest.length === 1) { nullable = true; s = rest[0]; continue; }
    }
    if (Array.isArray(s.type) && s.type.includes('null')) {
      nullable = true;
      s = { ...s, type: s.type.filter(t => t !== 'null') };
      if (s.type.length === 1) s = { ...s, type: s.type[0] };
      continue;
    }
    return { schema: s, nullable };
  }
}

const isObjectLike = v => v.type === 'object' || v.properties || (v.allOf?.length === 1 && v.allOf[0].$ref && isObjectDef(refName(v.allOf[0].$ref)));
const isObjectDef = n => !!defs[n].properties;
const constOf = p => (p?.const !== undefined && p.type === 'string' ? p.const : undefined);

// Shape of a def: record | enum | union | prim | json
function classify(name) {
  const d = defs[name];
  if (d.properties) return { kind: 'record' };
  const alts = d.oneOf ?? d.anyOf;
  if (d.type === 'string' && d.enum) return { kind: 'enum', values: d.enum };
  if (alts) {
    if (alts.every(a => a.type === 'string' && a.const !== undefined)) return { kind: 'enum', values: alts.map(a => a.const) };
    if (alts.every(a => a.type === 'integer')) return { kind: 'prim', type: intType(alts[0].format) };
    if (alts.every(a => a.type === 'string')) return { kind: 'prim', type: 'string' };
    if (alts.every(isObjectLike) && alts.filter(a => !Object.values(a.properties ?? {}).some(p => constOf(p) !== undefined)).length <= 1) return { kind: 'union' };
    return { kind: 'json' };
  }
  if (d.type === 'integer') return { kind: 'prim', type: intType(d.format) };
  if (PRIMS[d.type]) return { kind: 'prim', type: PRIMS[d.type] };
  if (d.type === 'object') return { kind: 'json' };
  return { kind: 'json' };
}

const out = [];
const emitted = new Map();
const queue = [];
const visit = name => { if (!emitted.has(name) && !queue.includes(name)) queue.push(name); };

function csType(schema, ctx) {
  const { schema: s, nullable } = unwrap(schema);
  let t;
  if (s.$ref) {
    const n = refName(s.$ref);
    const c = classify(n);
    if (c.kind === 'prim') t = c.type;
    else if (c.kind === 'json') t = 'JsonElement';
    else { visit(n); t = n; }
  } else if (s.type === 'array') {
    t = `IReadOnlyList<${csType(s.items, ctx)}>`;
  } else if (s.type === 'object' || s.additionalProperties) {
    t = 'IReadOnlyDictionary<string, JsonElement>';
  } else if (s.type === 'integer') {
    t = intType(s.format);
  } else if (PRIMS[s.type]) {
    t = PRIMS[s.type];
  } else if ((s.anyOf ?? s.oneOf)?.every(a => a.type === 'integer')) {
    t = 'int';
  } else {
    t = 'JsonElement';
  }
  return nullable ? `${t}?` : t;
}

// Flattened fields of an object-like schema: [{ json, cs, type, required, optional }]
function fieldsOf(s, ctx, skip = new Set()) {
  let props = {};
  let req = [];
  if (s.allOf?.length === 1 && s.allOf[0].$ref) {
    const d = defs[refName(s.allOf[0].$ref)];
    props = { ...d.properties };
    req = [...(d.required ?? [])];
  }
  Object.assign(props, s.properties ?? {});
  req = [...req, ...(s.required ?? [])];
  const fields = [];
  for (const [json, schema] of Object.entries(props)) {
    if (skip.has(json)) continue;
    const required = req.includes(json);
    let type = csType(schema, ctx);
    const isNullableValueOrRef = type.endsWith('?');
    if (!required && !isNullableValueOrRef) type += '?';
    let cs = json === '_meta' ? 'Meta' : pascal(json);
    if (cs === ctx) cs += 'Value';
    fields.push({ json, cs, type, required });
  }
  const seen = new Set();
  for (const f of fields) {
    if (seen.has(f.cs)) throw new Error(`duplicate member ${f.cs} in ${ctx}`);
    seen.add(f.cs);
  }
  return fields;
}

// AcpJson.Options applies camelCase, so only members whose wire name differs need an attribute.
const namedByPolicy = f => f.cs[0].toLowerCase() + f.cs.slice(1) === f.json;

function fieldLines(fields) {
  return fields.map(f => {
    const attrs = namedByPolicy(f) ? [] : [`[JsonPropertyName("${f.json}")]`];
    if (!f.required) attrs.push('[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]');
    return `    ${attrs.length ? attrs.join(' ') + ' ' : ''}public ${f.required ? 'required ' : ''}${f.type} ${f.cs} { get; init; }`;
  });
}

function emitRecord(name, base, fields, extra = []) {
  const lines = [`public sealed record ${name}${base ? ` : ${base}` : ''}`, '{', ...extra, ...fieldLines(fields), '}', ''];
  put(name, lines);
}

function put(name, lines) {
  if (emitted.has(name)) throw new Error(`type ${name} generated twice`);
  emitted.set(name, lines.join('\n'));
}

// Wire values that are the snake_case of the member name need no literal (and no per-member attribute); anything
// else gets an explicit name.
const snake = s => s.replace(/(?<!^)([A-Z])/g, '_$1').toLowerCase();

function emitEnum(name, values) {
  const plain = values.every(v => snake(pascal(String(v))) === v);
  const lines = [`[JsonConverter(typeof(${plain ? 'SnakeCaseEnumConverter' : 'JsonStringEnumConverter'}<${name}>))]`, `public enum ${name}`, '{'];
  for (const v of values) lines.push(plain ? `    ${pascal(String(v))},` : `    [JsonStringEnumMemberName("${v}")] ${pascal(String(v))},`);
  lines.push('}', '');
  put(name, lines);
}

function emitUnion(name) {
  const d = defs[name];
  const alts = d.oneOf ?? d.anyOf;
  const variants = [];
  const discriminators = new Set();
  for (const a of alts) {
    const consts = Object.entries(a.properties ?? {}).filter(([, p]) => constOf(p) !== undefined);
    if (consts.length > 1) throw new Error(`${name}: variant with several consts`);
    if (consts.length === 1) {
      const [prop, p] = consts[0];
      discriminators.add(prop);
      variants.push({ schema: a, prop, value: p.const, name: name + pascal(p.const) });
    } else {
      if (!a.allOf?.[0]?.$ref) throw new Error(`${name}: default variant needs a $ref`);
      const rn = refName(a.allOf[0].$ref);
      variants.push({ schema: a, prop: null, value: null, name: name + pascal(rn.startsWith(name) ? rn.slice(name.length) : rn) });
    }
  }
  if (variants.filter(v => !v.prop).length > 1) throw new Error(`${name}: more than one default variant`);

  put(name, [`[JsonConverter(typeof(${name}Converter))]`, `public abstract record ${name};`, '']);
  for (const v of variants) {
    const skip = new Set(v.prop ? [v.prop] : []);
    const fields = fieldsOf(v.schema, v.name, skip);
    const extra = v.prop ? [`    [JsonPropertyName("${v.prop}")] public string ${pascal(v.prop)} => "${v.value}";`] : [];
    if (v.prop && fields.some(f => f.cs === pascal(v.prop))) throw new Error(`${v.name}: discriminator member clashes with a field`);
    emitRecord(v.name, name, fields, extra);
  }

  const conv = [
    `internal sealed class ${name}Converter : JsonConverter<${name}>`, '{',
    `    public override ${name}? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)`, '    {',
    '        using var document = JsonDocument.ParseValue(ref reader);',
    '        var root = document.RootElement;',
    '        if (root.ValueKind != JsonValueKind.Object)',
    `            throw new JsonException("${name} must be a JSON object.");`,
    '',
  ];
  for (const prop of discriminators) {
    conv.push(`        if (root.TryGetProperty("${prop}", out var ${pascal(prop).toLowerCase()}Property) && ${pascal(prop).toLowerCase()}Property.ValueKind == JsonValueKind.String)`, '        {',
      `            switch (${pascal(prop).toLowerCase()}Property.GetString())`, '            {');
    for (const v of variants.filter(x => x.prop === prop)) conv.push(`                case "${v.value}": return root.Deserialize<${v.name}>(options);`);
    conv.push('            }', '        }', '');
  }
  const def = variants.find(v => !v.prop);
  conv.push(def ? `        return root.Deserialize<${def.name}>(options);` : `        throw new JsonException("Unknown ${name} variant.");`, '    }', '',
    `    public override void Write(Utf8JsonWriter writer, ${name} value, JsonSerializerOptions options) =>`,
    '        JsonSerializer.Serialize(writer, value, value.GetType(), options);', '}', '');
  emitted.set(`${name}Converter`, conv.join('\n'));
}

for (const r of ROOTS) visit(r);
while (queue.length) {
  const name = queue.shift();
  if (emitted.has(name)) continue;
  const c = classify(name);
  if (c.kind === 'record') emitRecord(name, null, fieldsOf(defs[name], name));
  else if (c.kind === 'enum') emitEnum(name, c.values);
  else if (c.kind === 'union') emitUnion(name);
  else throw new Error(`root ${name} is ${c.kind}`);
}

const methods = [];
for (const r of ROOTS) {
  const m = defs[r]['x-method'];
  if (m && !methods.some(x => x[0] === m)) methods.push([m, pascal(m)]);
}

const header = [
  '// <auto-generated>',
  '//   Generated by scripts/generate-acp-types.mjs from the pinned ACP schema. Do not edit; rerun the script.',
  '// </auto-generated>',
  '#nullable enable',
  'using System.Text.Json;',
  'using System.Text.Json.Serialization;',
  '',
  `namespace ${NAMESPACE};`,
  '',
  'public static class AcpMethods',
  '{',
  ...methods.map(([m, n]) => `    public const string ${n} = "${m}";`),
  '}',
  '',
];
const body = [...emitted.entries()].sort(([a], [b]) => a.localeCompare(b, 'en')).map(([, v]) => v);
mkdirSync(dirname(outPath), { recursive: true });
writeFileSync(outPath, [...header, ...body].join('\n').replace(/\n+$/, '\n'));
console.log(`wrote ${emitted.size} types to ${outPath}`);
