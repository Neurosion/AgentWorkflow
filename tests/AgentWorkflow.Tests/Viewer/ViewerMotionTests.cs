using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Tests.Architecture;
using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-motion.js run in Jint (glide with an injected clock, the flag diff, the class glue on fake nodes), plus text checks of the CSS and of the paint wiring. No browser.
public sealed class ViewerMotionTests
{
    private static string Viewer(string name) => File.ReadAllText(Path.Combine(SourceTree.Root, "viewer", name));

    private static string Css => Viewer("viewer.css").Replace("\r\n", "\n", StringComparison.Ordinal);

    private static JsHost Host()
    {
        var host = new JsHost("viewer-motion.js");
        host.Run("""
            globalThis.clock = 0;
            globalThis.queue = [];
            globalThis.writes = [];
            globalThis.opts = { now: () => clock, frame: (fn) => queue.push(fn) };
            // A scroll box that records every scrollTop/scrollLeft write.
            globalThis.box = () => {
              const el = { _t: 0, _l: 0 };
              Object.defineProperty(el, 'scrollTop', { get() { return this._t; }, set(v) { this._t = v; writes.push(['top', v]); } });
              Object.defineProperty(el, 'scrollLeft', { get() { return this._l; }, set(v) { this._l = v; writes.push(['left', v]); } });
              return el;
            };
            // Runs queued frames at each time in `times`, in order.
            globalThis.play = (times) => { for (const t of times) { clock = t; const due = queue; queue = []; due.forEach((fn) => fn()); } };
            globalThis.mapped = (m) => { const o = {}; for (const [k, v] of m) o[k] = v; return o; };
            globalThis.snap = (o) => new Map(Object.entries(o));
            """);
        return host;
    }

    private static double[] Writes(JsHost host, string axis) =>
        [.. host.Eval($"writes.filter((w) => w[0] === '{axis}').map((w) => w[1])").EnumerateArray().Select(e => e.GetDouble())];

    // M1
    [Fact]
    public void Css_durations_match_motion_constants()
    {
        var script = Viewer("viewer-motion.js");
        Regex.IsMatch(script, @"STATE_MS = 250;").ShouldBeTrue();
        Regex.IsMatch(script, @"OPEN_MS = 200;").ShouldBeTrue();
        Regex.IsMatch(script, @"FADE_MS = 150;").ShouldBeTrue();

        (string Selector, int Ms)[] hooks =
        [
            ("#guide.enter > *", 250), (".sheet .node.selected-in .box", 250), (".sheet .node.selected-out .box", 250), (".mv.sel-in .body", 200),
            (".mv.sel-in", 150), (".mv.sel-out", 150), (".mv.dim-in", 150), (".mv.dim-out", 150), (".tab.selected-in", 150), (".tab.selected-out", 150),
            (".role-btn.on-in", 150), (".role-btn.on-out", 150), (".sheet .node.faded-in, .sheet .edge.faded-in, .sheet .wire.faded-in", 150),
            (".sheet .node.faded-out, .sheet .edge.faded-out, .sheet .wire.faded-out", 150),
            (".sheet .region.faded-in > .frame, .sheet .region.faded-in .head, .sheet .region.faded-in > .sm", 150),
            (".sheet .region.faded-out > .frame, .sheet .region.faded-out .head, .sheet .region.faded-out > .sm", 150),
            (".btn", 150), (".code .line", 150), (".sheet .node", 150), (".sheet .edge", 150), (".sheet .wire", 150), (".sheet .region > .frame, .sheet .region .head, .sheet .region > .sm", 150),
        ];
        var missing = hooks.Where(h => !Regex.IsMatch(Css, $@"^{Regex.Escape(h.Selector)} \{{[^}}]*\b(?:animation|transition)[^;}}]*\b{h.Ms}ms", RegexOptions.Multiline)).Select(h => h.Selector).ToList();
        missing.ShouldBeEmpty();

        var all = Regex.Matches(Css, @"(?<![\w.])(\d+(?:\.\d+)?)(ms|s)\b").Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * (m.Groups[2].Value == "s" ? 1000 : 1)).ToList();
        all.ShouldNotBeEmpty();
        all.ShouldAllBe(d => d > 0 && d < 500);
    }

    // M2
    [Fact]
    public void Every_hook_names_an_existing_keyframe_on_the_right_property()
    {
        var used = Regex.Matches(Css, @"animation:\s*(aw-[\w-]+)").Select(m => m.Groups[1].Value).Distinct().ToList();
        var defined = Regex.Matches(Css, @"@keyframes (aw-[\w-]+) \{(?<body>.*)\}$", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups["body"].Value);

        used.Where(u => !defined.ContainsKey(u)).ShouldBeEmpty();
        (string Name, string[] Properties)[] expected =
        [
            ("aw-enter", ["opacity", "transform"]), ("aw-open", ["max-height", "opacity"]), ("aw-sel-in", ["background-color"]), ("aw-sel-out", ["background-color"]),
            ("aw-dim-in", ["opacity"]), ("aw-dim-out", ["opacity"]), ("aw-pick", ["stroke"]), ("aw-unpick", ["stroke"]),
            ("aw-tab-in", ["background-color", "color"]), ("aw-tab-out", ["background-color", "color"]), ("aw-role-in", ["box-shadow", "border-color"]),
            ("aw-role-out", ["box-shadow", "border-color"]), ("aw-faded-in", ["opacity"]), ("aw-faded-out", ["opacity"]),
        ];
        expected.Where(e => !defined.TryGetValue(e.Name, out var body) || e.Properties.Any(p => !body.Contains(p + ":"))).Select(e => e.Name).ShouldBeEmpty();
        expected.Select(e => e.Name).ShouldAllBe(n => used.Contains(n));
    }

    // M3
    [Fact]
    public void Reduced_motion_block_is_one_and_universal()
    {
        var blocks = Regex.Matches(Css, @"@media \(prefers-reduced-motion: reduce\) \{(?<body>[^@]*?)\n\}").ToList();

        blocks.Count.ShouldBe(1);
        var body = blocks[0].Groups["body"].Value;
        body.ShouldContain("*, *::before, *::after");
        body.ShouldContain("animation: none !important");
        body.ShouldContain("transition: none !important");
        var others = Regex.Matches(Css, @"@media (?!\(prefers-reduced-motion)[^{]*\{(?<body>(?:[^{}]|\{[^}]*\})*)\}").Select(m => m.Groups["body"].Value);
        others.Where(o => o.Contains("animation") || o.Contains("transition")).ShouldBeEmpty();
    }

    // M4
    [Fact]
    public void At_eases_out_and_clamps()
    {
        var host = Host();
        var series = host.Eval("Array.from({ length: 26 }, (_, i) => AwMotion.at(0, 100, i * 10, 250))").EnumerateArray().Select(e => e.GetDouble()).ToList();

        series[0].ShouldBe(0);
        series[25].ShouldBe(100);
        series.Zip(series.Skip(1)).ShouldAllBe(p => p.Second >= p.First);
        host.Eval("AwMotion.at(0, 100, 125, 250)").GetDouble().ShouldBeGreaterThan(50);
        host.Eval("AwMotion.at(0, 100, -10, 250)").GetDouble().ShouldBe(0);
        host.Eval("AwMotion.at(0, 100, 400, 250)").GetDouble().ShouldBe(100);
        host.Eval("AwMotion.at(0, 100, 5, 0)").GetDouble().ShouldBe(100);
        var back = host.Eval("AwMotion.at(100, 0, 125, 250)").GetDouble();
        back.ShouldBeInRange(0, 50);
    }

    // M5
    [Theory]
    [InlineData("{ top: 300 }", "top", "left")]
    [InlineData("{ left: 300 }", "left", "top")]
    public void Glide_tweens_scroll_with_injected_clock(string target, string moved, string still)
    {
        var host = Host();
        host.Run($"globalThis.el = box(); AwMotion.glide(el, {target}, opts); play([0, 50, 100, 150, 200, 250, 300]);");

        var values = Writes(host, moved);
        values.Count(v => v > 0 && v < 300).ShouldBeGreaterThanOrEqualTo(2);
        values[^1].ShouldBe(300);
        Writes(host, still).ShouldBeEmpty();
        host.Eval("queue.length").GetInt32().ShouldBe(0);
    }

    [Fact]
    public void Glide_moves_both_axes()
    {
        var host = Host();
        host.Run("globalThis.el = box(); AwMotion.glide(el, { top: 200, left: 100 }, opts); play([0, 100, 250]);");

        host.Eval("[el.scrollTop, el.scrollLeft]").EnumerateArray().Select(e => e.GetDouble()).ShouldBe([200, 100]);
    }

    // M6
    [Fact]
    public void Reduced_skips_glide_and_probe_reads_media()
    {
        var host = Host();
        host.Run("globalThis.el = box(); globalThis.asked = 0; AwMotion.glide(el, { top: 300 }, { reduced: true, now: () => 0, frame: () => { asked++; } });");

        host.Eval("el.scrollTop").GetDouble().ShouldBe(300);
        host.Eval("asked").GetInt32().ShouldBe(0);
        host.Eval("AwMotion.reduced()").GetBoolean().ShouldBeFalse();
        host.Run("globalThis.matchMedia = (q) => ({ matches: q === '(prefers-reduced-motion: reduce)' });");
        host.Eval("AwMotion.reduced()").GetBoolean().ShouldBeTrue();
        host.Run("globalThis.matchMedia = () => ({ matches: false });");
        host.Eval("AwMotion.reduced()").GetBoolean().ShouldBeFalse();
        host.Run("globalThis.matchMedia = () => ({ matches: true });");
        host.Eval("(() => { const e = box(); AwMotion.glide(e, { top: 40 }, { now: () => 0, frame: () => { throw new Error('no frame'); } }); return e.scrollTop; })()").GetDouble().ShouldBe(40);
    }

    // M7
    [Fact]
    public void Glide_retarget_and_zero_distance()
    {
        var host = Host();
        host.Run("""
            globalThis.el = box();
            AwMotion.glide(el, { top: 300 }, opts); play([0, 100]);
            globalThis.mark = writes.length;
            AwMotion.glide(el, { top: 600 }, opts); play([100, 150, 200, 250, 300, 400]);
            """);

        var after = host.Eval("writes.slice(mark).map((w) => w[1])").EnumerateArray().Select(e => e.GetDouble()).ToList();
        after.ShouldAllBe(v => v > 0 && v <= 600);
        after[^1].ShouldBe(600);
        host.Eval("el.scrollTop").GetDouble().ShouldBe(600);

        host.Run("globalThis.same = box(); writes.length = 0; AwMotion.glide(same, { top: 0 }, opts);");
        host.Eval("queue.length").GetInt32().ShouldBe(0);
        host.Eval("writes.length").GetInt32().ShouldBe(0);
        host.Run("AwMotion.glide(same, { top: NaN }, opts);");
        host.Eval("same.scrollTop").GetDouble().ShouldBe(0);
    }

    // M8
    [Fact]
    public void Flips_reports_only_changed_flags_of_known_keys()
    {
        var host = Host();
        string Flip(string before, string after) => host.Eval($"mapped(AwMotion.flips(snap({before}), snap({after})))").GetRawText();

        Flip("{ a: ['selected'] }", "{ a: [] }").ShouldBe("""{"a":["selected-out"]}""");
        Flip("{ a: [] }", "{ a: ['selected'] }").ShouldBe("""{"a":["selected-in"]}""");
        Flip("{ a: ['x'] }", "{ a: ['x'] }").ShouldBe("{}");
        Flip("{}", "{ a: ['x'] }").ShouldBe("{}");
        Flip("{ a: ['x'] }", "{}").ShouldBe("{}");
        Flip("{ a: ['sel'] }", "{ a: ['dim'] }").ShouldBe("""{"a":["sel-out","dim-in"]}""");
        Flip("{}", "{}").ShouldBe("{}");
        Flip("{ a: [] }", "{ a: ['x', 'x'] }").ShouldBe("""{"a":["x-in"]}""");
    }

    // M9
    [Fact]
    public void Carry_mark_add_flip_classes_and_no_style()
    {
        var host = Host();
        host.Run("""
            const node = (key, flags) => {
              const set = new Set(flags);
              return { key, flags: set, styled: false, classList: { add(...n) { n.forEach((x) => set.add(x)); }, contains: (n) => set.has(n) },
                setAttribute(name) { if (name === 'style') this.styled = true; } };
            };
            globalThis.rootOf = (nodes) => ({ querySelectorAll: (sel) => (sel === '.x' ? nodes : []) });
            globalThis.keyOf = (n) => n.key;
            globalThis.flagsOf = (n) => ['on', 'dim'].filter((f) => n.flags.has(f));
            globalThis.nodes = [node('a', ['on']), node('b', []), node('', ['on']), node('c', ['dim'])];
            globalThis.root = rootOf(nodes);
            globalThis.before = AwMotion.carry(root, '.x', keyOf, flagsOf);
            nodes[0].flags.delete('on'); nodes[1].flags.add('on'); nodes[3].flags.add('on');
            AwMotion.mark(root, before, '.x', keyOf, flagsOf);
            """);

        host.Eval("[...before.keys()]").EnumerateArray().Select(e => e.GetString()).ShouldBe(["a", "b", "c"]);
        host.Eval("nodes.map((n) => [...n.flags].sort().join('+'))").EnumerateArray().Select(e => e.GetString()).ShouldBe(["on-out", "on+on-in", "on", "dim+on+on-in"]);
        host.Eval("nodes.some((n) => n.styled)").GetBoolean().ShouldBeFalse();
        host.Eval("AwMotion.carry(root, '.none', keyOf, flagsOf).size").GetInt32().ShouldBe(0);
        host.Run("AwMotion.mark(root, new Map(), '.none', keyOf, flagsOf);");
    }

    // M10
    [Theory]
    [InlineData("viewer.js", "AwMotion.carry(guide, '.mv[data-move]', cardKey, cardFlags)", "guide.textContent = '';", "AwMotion.mark(guide, kept, '.mv[data-move]', cardKey, cardFlags)")]
    [InlineData("viewer.js", "AwMotion.carry(first, '.tab', tabKey, tabFlags)", "first.textContent = '';", "AwMotion.mark(first, kept[0], '.tab', tabKey, tabFlags)")]
    [InlineData("viewer-map.js", "globalThis.AwMotion.carry(svg, PARTS, partKey, partFlags)", "while (svg.firstChild) svg.removeChild(svg.firstChild);\n    svg.setAttribute", "globalThis.AwMotion.mark(svg, kept, PARTS, partKey, partFlags)")]
    [InlineData("viewer-map.js", "globalThis.AwMotion.carry(box, '.role-btn', roleKey, roleFlags)", "while (box.firstChild) box.removeChild(box.firstChild);", "globalThis.AwMotion.mark(box, kept, '.role-btn', roleKey, roleFlags)")]
    public void Each_rebuild_site_carries_before_and_marks_after(string file, string carry, string clear, string mark)
    {
        var text = Viewer(file).Replace("\r\n", "\n", StringComparison.Ordinal);

        text.ShouldContain(carry);
        text.ShouldContain(clear);
        text.ShouldContain(mark);
        text.IndexOf(carry, StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf(clear, StringComparison.Ordinal));
        text.LastIndexOf(mark, StringComparison.Ordinal).ShouldBeGreaterThan(text.IndexOf(clear, StringComparison.Ordinal));
    }

    [Fact]
    public void Map_keys_and_flags_follow_the_technical_direction()
    {
        var map = Viewer("viewer-map.js");

        map.ShouldContain("const PARTS = '.sheet .node, .sheet .region, .sheet .edge, .sheet .wire';");
        map.ShouldContain("get('data-key')");
        map.ShouldContain("get('data-type')");
        map.ShouldContain("[get('data-type'), get('data-from'), get('data-to')].join('/')");
        map.ShouldContain("get('data-lines')");
        map.ShouldContain("flags.push('faded')");
        map.ShouldContain("item.setAttribute('data-role', role)");
    }

    // M11 (viewer.js needs a real DOM, so the three conditions are checked in the source)
    [Fact]
    public void Guide_enter_only_on_real_state_change()
    {
        var text = Viewer("viewer.js").Replace("\r\n", "\n", StringComparison.Ordinal);

        text.ShouldContain("const same = view.shownKey === key;");
        text.ShouldContain("const kept = same ? AwMotion.carry(");
        text.ShouldContain("if (!same && shown) restartEnter(guide);");
        text.ShouldContain("if (kept !== null) AwMotion.mark(guide, kept,");
        var restart = text[text.IndexOf("function restartEnter", StringComparison.Ordinal)..];
        restart.ShouldStartWith("function restartEnter(guide) {\n    guide.classList.remove('enter');\n    void guide.offsetWidth;\n    guide.classList.add('enter');");
        text.ShouldContain("'data-move': String(index)");
    }

    // M12
    [Theory]
    [InlineData("state(type, state) {", "setNav(selectedAt(nav, type, state))")]
    [InlineData("const choose = (name) =>", "setNav(AwNav.selectType(view.nav, name), { reveal: true })")]
    [InlineData("$('back').addEventListener('click'", "setNav(AwNav.back(view.nav), { reveal: true })")]
    [InlineData("role: (role) =>", "setNav(nav.roles.includes(role)")]
    [InlineData("pick.addEventListener('click', () => setNav(AwNav.pickMove", "AwNav.pickMove(view.nav, chosen ? null : index)")]
    [InlineData("setNav(next, { reveal: event.key !== 'Escape' });", "setNav(next")]
    [InlineData("const follow = (state) =>", "setNav(AwNav.follow(view.nav, state), { reveal: true })")]
    public void Every_selection_path_routes_through_setNav(string anchor, string call)
    {
        var text = Viewer("viewer.js");
        var at = text.IndexOf(anchor, StringComparison.Ordinal);

        at.ShouldBeGreaterThanOrEqualTo(0, anchor);
        text.IndexOf(call, at, StringComparison.Ordinal).ShouldBeGreaterThanOrEqualTo(at);
        Regex.Matches(text, @"view\.shownKey\s*=[^=]").Count.ShouldBe(1);
    }

    [Fact]
    public void Scrolling_writers_glide_and_only_the_guide_restore_writes_directly()
    {
        var text = Viewer("viewer.js");

        text.ShouldContain("AwMotion.glide($('source'), { top: row.offsetTop - 40 });");
        text.ShouldContain("AwMotion.glide(mapPane, { left: mapPane.scrollLeft + left, top: mapPane.scrollTop + top });");
        Regex.Matches(text, @"[\w.$()']*\bscroll(Top|Left)\s*[-+]?=(?!=)[^;]*;").Select(m => m.Value).ShouldBe(["guide.scrollTop = keep;"], ignoreOrder: true);
    }

    // M13
    [Fact]
    public void Map_pane_user_scrolls_stay_instant()
    {
        var map = Viewer("viewer-map.js");

        Regex.Matches(map, @"pane\.scroll(Left|Top) = ").Count.ShouldBe(10);
        map.ShouldNotContain("AwMotion.glide");
        Css.ShouldNotContain("scroll-behavior");
    }
}
