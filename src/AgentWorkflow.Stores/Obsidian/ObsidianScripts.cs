using System.Text.Json;

namespace AgentWorkflow.Stores.Obsidian;

// JS sent to `obsidian eval` (contract: Obsidian/ObsidianContracts.cs). Each script is a fixed template; every caller value rides in the
// single `D` JSON literal, which System.Text.Json's default encoder escapes to pure ASCII (no quotes, `<`, `'`, `+`, line separators
// or non-ASCII survive raw), so data can never become code. Each script resolves to JSON.stringify of an envelope.
internal static class ObsidianScripts
{
    // cyrb53 over UTF-16 code units: a safe integer (< 2^53), so it round-trips through JSON as a long.
    private const string Prelude = """
        const H=s=>{let a=0xdeadbeef,b=0x41c6ce57;for(let i=0;i<s.length;i++){const c=s.charCodeAt(i);a=Math.imul(a^c,2654435761);b=Math.imul(b^c,1597334677);}
        a=Math.imul(a^(a>>>16),2246822507);a^=Math.imul(b^(b>>>13),3266489909);b=Math.imul(b^(b>>>16),2246822507);b^=Math.imul(a^(a>>>13),3266489909);
        return 4294967296*(2097151&b)+(a>>>0);};
        const A=s=>s.replace(/[^\x00-\x7e]/g,c=>String.fromCharCode(92)+'u'+('0000'+c.charCodeAt(0).toString(16)).slice(-4));
        const ok=v=>A(JSON.stringify({ok:true,v}));
        const bad=(err,msg)=>A(JSON.stringify({err,msg}));
        const file=()=>app.vault.getAbstractFileByPath(D.path);
        const gone=()=>bad('unknown-item',"Unknown item '"+D.id+"'.");
        """;

    public static string Read(string path, string id) => Wrap(new { path, id }, """
        if(!file())return gone();
        try{const text=await app.vault.read(file());return ok({text,token:H(text)});}
        catch(e){if(!file())return gone();throw e;}
        """);

    // Tokens of the notes <folder>/<id>.md as {id: token}; a missing or empty (tombstone) note is left out. Reads run in parallel so
    // one eval covers a whole plan read set inside the eval time window.
    public static string Tokens(string folder, IReadOnlyList<string> ids) => Wrap(new { folder, ids }, """
        const pre=D.folder?D.folder+'/':'';
        const got=await Promise.all(D.ids.map(async id=>{const f=app.vault.getAbstractFileByPath(pre+id+'.md');if(!f)return null;
        try{const text=await app.vault.read(f);return text===''?null:[id,H(text)];}
        catch(e){if(app.vault.getAbstractFileByPath(f.path))throw e;return null;}}));
        return ok(Object.fromEntries(got.filter(x=>x!==null)));
        """);

    // One page: notes directly under `folder` whose path sorts after `after` (null = from the start), at most `limit`, in path order.
    // `next` is the last path of a full page (the cursor for the following page), null on a short one. A cursor, not an offset, so a note
    // created or deleted between pages cannot shift a page boundary.
    // `filter` (ObsidianListFilter, null = none) drops a note before its text is read, but only on proof from app.metadataCache: the
    // cache entry matches the file's mtime and size, postdates this app's last Write of it (__awWritten), and its frontmatter lacks a
    // filtered key or holds a printable-ASCII string that differs (fields compared after `[[id]]` unwrapping, like ObsidianNoteCodec), or
    // a `present` key is missing, null or ''.
    // Any other value (number, list, non-ASCII, a different YAML typing) keeps the note; C# filters the decoded items again.
    public static string Find(string folder, string? after, int limit, ObsidianListFilter? filter = null) =>
        Wrap(new { folder, after, limit, filter = filter is null ? null : new { states = filter.States, fields = filter.Fields, present = filter.Present } }, """
        const pre=D.folder?D.folder+'/':'';const out=[];
        const mc=app.metadataCache;const fc=mc&&mc.fileCache;const wr=globalThis.__awWritten;
        const plain=v=>typeof v==='string'&&/^[\x20-\x7e]*$/.test(v);
        const unlink=s=>{const m=/^\[\[([^\[\]|#]+)(?:[|#][^\[\]]*)?\]\]$/.exec(s);return m?m[1].trim():s;};
        const may=f=>{const F=D.filter;if(!F||!fc)return true;
        const c=fc[f.path];if(!c||c.mtime!==f.stat.mtime||c.size!==f.stat.size)return true;
        const w=wr&&wr.get(f.path);if(w!==undefined){if(c.mtime<w)return true;wr.delete(f.path);}
        const m=mc.getFileCache(f);const fm=m&&m.frontmatter;if(!fm||typeof fm!=='object'||Array.isArray(fm))return true;
        const has=k=>Object.prototype.hasOwnProperty.call(fm,k);
        if(F.states){if(!has('state'))return false;if(plain(fm.state)&&!F.states.includes(fm.state))return false;}
        for(const k of Object.keys(F.fields)){if(!has(k))return false;if(plain(fm[k])&&unlink(fm[k])!==F.fields[k])return false;}
        if(F.present)for(const k of F.present){if(!has(k)||fm[k]===null||fm[k]==='')return false;}
        return true;};
        const page=app.vault.getMarkdownFiles().filter(f=>{
        if(!f.path.startsWith(pre)||!f.path.endsWith('.md'))return false;
        const id=f.path.slice(pre.length,-3);
        return id!==''&&!id.includes('/')&&(D.after===null||f.path>D.after)&&may(f);})
        .sort((a,b)=>a.path<b.path?-1:a.path>b.path?1:0).slice(0,D.limit);
        for(const f of page){
        const id=f.path.slice(pre.length,-3);
        try{const text=await app.vault.read(f);out.push({id,text,token:H(text)});}catch(e){if(app.vault.getAbstractFileByPath(f.path))throw e;}}
        return ok({notes:out,next:page.length===D.limit?page[page.length-1].path:null});
        """);

    // An existing note that is exactly '' is a tombstone left by a Delete whose file removal never ran: Create takes it over with a
    // swap that only fires on '' (atomic, so two racers over one tombstone yield one winner). Any non-empty note is item-exists.
    public static string Create(string folder, string path, string id, string text) => Wrap(new { folder, path, id, text }, """
        if(D.folder&&!app.vault.getAbstractFileByPath(D.folder)){
        try{await app.vault.createFolder(D.folder);}catch(e){if(!app.vault.getAbstractFileByPath(D.folder))throw e;}}
        for(let i=0;i<3;i++){
        try{await app.vault.create(D.path,D.text);return ok({token:H(D.text)});}
        catch(e){if(!/already exists/i.test(String(e&&e.message)))throw e;}
        if(!file())continue;
        let hit=false;
        try{await app.vault.process(file(),d=>{if(d===''){hit=true;return D.text;}return d;});}
        catch(e){if(!file())continue;throw e;}
        if(hit)return ok({token:H(D.text)});
        break;}
        return bad('item-exists',"Item '"+D.id+"' already exists.");
        """);

    // Compare-and-swap inside the process callback: read, hash compare and write happen in one synchronous step of the app's JS thread.
    // Marks the note written (time before the swap) so a filtered Find distrusts its cached frontmatter until the cache re-indexes it.
    public static string Write(string path, string id, long expected, string text) => Wrap(new { path, id, expected, text }, """
        if(!file())return gone();
        (globalThis.__awWritten??(globalThis.__awWritten=new Map())).set(D.path,Date.now());
        let hit=false;
        try{await app.vault.process(file(),d=>{if(H(d)===D.expected){hit=true;return D.text;}return d;});}
        catch(e){if(!file())return gone();throw e;}
        return hit?ok({token:H(D.text)}):bad('stale-token','Item '+D.id+' changed since it was read.');
        """);

    // The callback cannot delete, so it swaps the note for an empty tombstone (any token-holder is stale from that instant), then the file goes. A tombstone that outlives a failed delete reads as missing and Create may reclaim it.
    public static string Delete(string path, string id, long expected) => Wrap(new { path, id, expected }, """
        if(!file())return gone();
        let hit=false;
        try{await app.vault.process(file(),d=>{if(H(d)===D.expected){hit=true;return '';}return d;});}
        catch(e){if(!file())return gone();throw e;}
        if(!hit)return bad('stale-token','Item '+D.id+' changed since it was read.');
        const f=file();if(f)await app.vault.delete(f);
        return ok(true);
        """);

    // Counter note: the file holds one number. Creating it is exclusive and updating it is a process swap, so two bumps never read the same number.
    public static string Bump(string path, long floor) => Wrap(new { path, floor }, """
        const f0=()=>app.vault.getAbstractFileByPath(D.path);
        for(let i=0;i<3;i++){
        if(!f0()){
        const dir=D.path.slice(0,D.path.lastIndexOf('/'));
        if(dir&&!app.vault.getAbstractFileByPath(dir)){try{await app.vault.createFolder(dir);}catch(e){if(!app.vault.getAbstractFileByPath(dir))throw e;}}
        const n=D.floor+1;
        try{await app.vault.create(D.path,String(n));return ok({n});}
        catch(e){if(!/already exists/i.test(String(e&&e.message)))throw e;}
        continue;}
        let n=0;
        try{await app.vault.process(f0(),d=>{const c=parseInt(d,10);n=Math.max(Number.isFinite(c)?c:0,D.floor)+1;return String(n);});}
        catch(e){if(!f0())continue;throw e;}
        return ok({n});}
        return bad('plan-contended','Counter '+D.path+' is contended.');
        """);

    // Gives a counter number back: a process swap moves the note from n to n-1 only while it still holds n. Missing note: nothing to give back.
    public static string Unbump(string path, long n) => Wrap(new { path, n }, """
        const f=app.vault.getAbstractFileByPath(D.path);
        if(!f)return ok(false);
        let moved=false;
        await app.vault.process(f,d=>{if(parseInt(d,10)===D.n){moved=true;return String(D.n-1);}return d;});
        return ok(moved);
        """);

    // Leases: a Map on globalThis, so check-and-set is atomic in the app and no file or token is touched. `now` comes from C#.
    public static string Acquire(string key, string owner, long now, long ttlMs) => Wrap(new { key, owner, now, ttlMs }, """
        const m=globalThis.__awLeases??(globalThis.__awLeases=new Map());
        const e=m.get(D.key);
        if(e&&e.owner!==D.owner&&e.until>D.now)return bad('plan-contended',"Item '"+D.key+"' is leased by '"+e.owner+"'.");
        const until=D.now+D.ttlMs;m.set(D.key,{owner:D.owner,until});
        return ok({until});
        """);

    public static string Release(string key, string owner, long until) => Wrap(new { key, owner, until }, """
        const m=globalThis.__awLeases;const e=m&&m.get(D.key);
        if(!e||e.owner!==D.owner||e.until!==D.until)return ok(false);
        m.delete(D.key);return ok(true);
        """);

    private static string Wrap(object data, string body) =>
        $"(async()=>{{const D={JsonSerializer.Serialize(data)};{Prelude}{body}}})()".ReplaceLineEndings(" ");
}
