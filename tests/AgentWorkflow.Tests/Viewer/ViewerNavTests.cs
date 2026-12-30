using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

// viewer/viewer-nav.js run in Jint: the view-state reducer, key routing and pane limits. No DOM.
public sealed class ViewerNavTests
{
    private const string Workflow = """
        var wf = { types: [
          { name: 'story', initial: 'backlog' },
          { name: 'task', initial: 'open' },
          { name: 'flag', initial: 'raised' } ] };
        var N = AwNav;
        var s0 = N.initial(wf, { type: 'story', state: 'backlog' });
        """;

    private static JsHost Host()
    {
        var host = new JsHost("viewer-nav.js");
        host.Run(Workflow);
        return host;
    }

    [Fact]
    public void N1_Initial_state_has_an_empty_back_path()
    {
        var host = Host();
        host.Eval("s0.back.length").GetInt32().ShouldBe(0);
        host.Eval("s0.state").GetString().ShouldBe("backlog");
        host.Eval("N.initial(wf, null).type").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public void N2_Back_returns_through_the_followed_states_in_order()
    {
        var host = Host();
        host.Run("var a = N.follow(N.follow(s0, 'definition-review'), 'defined'); var b = N.back(a); var c = N.back(b);");
        host.Eval("a.state").GetString().ShouldBe("defined");
        host.Eval("b.state").GetString().ShouldBe("definition-review");
        host.Eval("c.state").GetString().ShouldBe("backlog");
        host.Eval("c.type").GetString().ShouldBe("story");
    }

    [Fact]
    public void N3_Back_on_an_empty_path_changes_nothing_however_often()
    {
        var host = Host();
        host.Run("var once = N.back(s0); var twice = N.back(once);");
        host.Eval("JSON.stringify(once) === JSON.stringify(s0)").GetBoolean().ShouldBeTrue();
        host.Eval("JSON.stringify(twice) === JSON.stringify(s0)").GetBoolean().ShouldBeTrue();
    }

    // NV-1
    [Fact]
    public void Picking_a_type_in_the_overview_leaves_the_input_alone_and_selecting_a_type_clears_it()
    {
        var host = Host();
        host.Run("var all = N.selectType(s0, null); var before = JSON.stringify(all); var a = N.pickOverviewType(all, 'story'); var b = N.pickOverviewType(a, null); var c = N.selectType(a, 'task'); var d = N.selectType(a, null);");

        host.Eval("a.overviewType").GetString().ShouldBe("story");
        host.Eval("JSON.stringify(all) === before").GetBoolean().ShouldBeTrue();
        host.Eval("JSON.stringify([all.overviewType, b.overviewType, c.overviewType, d.overviewType])").GetString().ShouldBe("[null,null,null,null]");
    }

    [Fact]
    public void N5_Line_kinds_toggle_independently()
    {
        var host = Host();
        host.Run("var a = N.toggleKind(s0, 'creates'); var b = N.toggleKind(a, 'runs'); var c = N.toggleKind(b, 'creates');");
        host.Eval("a.hidden").ToString().ShouldBe("""["creates"]""");
        host.Eval("b.hidden").ToString().ShouldBe("""["creates","runs"]""");
        host.Eval("c.hidden").ToString().ShouldBe("""["runs"]""");
    }

    [Fact]
    public void N6_Picked_roles_add_without_duplicates_and_show_all_clears()
    {
        var host = Host();
        host.Run("var a = N.pickRole(s0, 'dev'); var b = N.pickRole(a, 'qa'); var c = N.pickRole(b, 'dev'); var d = N.showAllRoles(c);");
        host.Eval("a.roles").ToString().ShouldBe("""["dev"]""");
        host.Eval("b.roles").ToString().ShouldBe("""["dev","qa"]""");
        host.Eval("c.roles").ToString().ShouldBe("""["dev","qa"]""");
        host.Eval("d.roles").ToString().ShouldBe("[]");
    }

    [Fact]
    public void N7_Focus_saves_the_view_and_the_second_press_hands_it_back()
    {
        var host = Host();
        host.Run("var a = N.focus(s0, { zoom: 1.5, left: 40, top: 10 }); var b = N.focus(a, { zoom: 9, left: 9, top: 9 });");
        host.Eval("a.focus").ToString().ShouldBe("""{"zoom":1.5,"left":40,"top":10}""");
        host.Eval("b.focus").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        host.Eval("b.restore").ToString().ShouldBe("""{"zoom":1.5,"left":40,"top":10}""");
    }

    [Fact]
    public void N8_Esc_peels_focus_then_dimming_and_part_then_move_then_selection()
    {
        var host = Host();
        host.Run("var L = N.focus(N.pickPart(N.pickMove(s0, 'drafted'), 'description'), { zoom: 2, left: 1, top: 2 });"
                 + "var e1 = N.escape(L); var e2 = N.escape(e1); var e3 = N.escape(e2);");
        host.Eval("e1.focus === null && e1.part === 'description' && e1.dimming && e1.move === 'drafted'").GetBoolean().ShouldBeTrue();
        host.Eval("e1.restore.zoom").GetInt32().ShouldBe(2);
        host.Eval("e2.dimming === false && e2.part === null && e2.move === 'drafted'").GetBoolean().ShouldBeTrue();
        host.Eval("e3.move === null && e3.state === 'backlog' && e3.type === 'story'").GetBoolean().ShouldBeTrue();
        host.Run("var e4 = N.escape(e3);");
        host.Eval("JSON.stringify(e4) === JSON.stringify(e3)").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void N8_Each_layer_alone_clears_in_one_press()
    {
        var host = Host();
        host.Run("var f = N.escape(N.focus(s0, { zoom: 1, left: 0, top: 0 }));"
                 + "var p = N.escape(N.pickPart(N.selectType(s0, 'story'), 'description'));"
                 + "var m = N.escape(Object.assign(N.pickMove(N.selectType(s0, 'story'), 'x'), { dimming: false }));");
        host.Eval("f.focus").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        host.Eval("p.part === null && p.dimming === false").GetBoolean().ShouldBeTrue();
        host.Eval("m.move").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public void N8_Esc_with_no_state_selected_gives_all_types()
    {
        var host = Host();
        host.Run("var a = N.escape(N.initial(wf, { type: 'story' }));");
        host.Eval("a.type").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        host.Eval("a.state").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public void N9_Esc_with_focus_and_part_keeps_the_part_on_the_first_press()
    {
        var host = Host();
        host.Run("var a = N.escape(N.focus(N.pickPart(s0, 'description'), { zoom: 1, left: 0, top: 0 }));");
        host.Eval("a.part").GetString().ShouldBe("description");
        host.Eval("a.focus").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Theory]
    [InlineData("ArrowRight")]
    [InlineData("ArrowLeft")]
    [InlineData("Escape")]
    public void N10_Keys_typed_in_a_text_field_are_not_handled_and_the_lookup_is_not_asked(string key)
    {
        var host = Host();
        host.Run($"var asked = 0; var r = N.key(s0, '{key}', true, function () {{ asked++; return 'definition-review'; }});");
        host.Eval("r").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        host.Eval("asked").GetInt32().ShouldBe(0);
    }

    [Fact]
    public void N11_Arrow_keys_follow_the_next_forward_state_and_go_back()
    {
        var host = Host();
        host.Run("var r = N.key(s0, 'ArrowRight', false, 'definition-review');"
                 + "var none = N.key(s0, 'ArrowRight', false, undefined);"
                 + "var l = N.key(r, 'ArrowLeft', false, undefined);"
                 + "var other = N.key(s0, 'a', false, 'x');");
        host.Eval("r.state").GetString().ShouldBe("definition-review");
        host.Eval("r.back").ToString().ShouldBe("""["backlog"]""");
        host.Eval("JSON.stringify(none) === JSON.stringify(s0)").GetBoolean().ShouldBeTrue();
        host.Eval("l.state").GetString().ShouldBe("backlog");
        host.Eval("other").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public void N12_Selecting_a_type_starts_at_its_initial_state_and_clears_the_trail()
    {
        var host = Host();
        host.Run("var busy = N.pickMove(N.pickPart(N.pickRole(N.follow(s0, 'defined'), 'dev'), 'description'), 'x');"
                 + "var t = N.selectType(busy, 'task'); var all = N.selectType(busy, null);");
        host.Eval("t.type === 'task' && t.state === 'open' && t.back.length === 0 && t.roles.length === 0 && t.part === null && t.move === null").GetBoolean().ShouldBeTrue();
        host.Eval("all.type === null && all.state === null").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void N13_Expand_all_opens_every_type_and_collapse_all_closes_them_and_shows_all_types()
    {
        var host = Host();
        host.Run("var e = N.expandAll(s0, ['story', 'task', 'flag']); var c = N.collapseAll(e);");
        host.Eval("e.expanded").ToString().ShouldBe("""["story","task","flag"]""");
        host.Eval("c.expanded.length === 0 && c.type === null && c.state === null").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void N14_The_last_open_pane_cannot_collapse()
    {
        var host = Host();
        host.Eval("N.canCollapse([true, true, true], 0)").GetBoolean().ShouldBeTrue();
        host.Eval("N.canCollapse([true, false, false], 0)").GetBoolean().ShouldBeFalse();
        host.Eval("N.canCollapse([false, true, false], 1)").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(400, 400, 100, 500, 300)]
    [InlineData(400, 400, -1000, 180, 620)]
    [InlineData(400, 400, 1000, 620, 180)]
    [InlineData(150, 150, -100, 150, 150)]
    [InlineData(400, 400, 0, 400, 400)]
    public void N15_Split_keeps_the_sum_and_each_side_at_its_minimum(int left, int right, int dx, int wantLeft, int wantRight)
    {
        var host = Host();
        var result = host.Eval($"N.split({left}, {right}, {dx})");
        result[0].GetInt32().ShouldBe(wantLeft);
        result[1].GetInt32().ShouldBe(wantRight);
        (result[0].GetInt32() + result[1].GetInt32()).ShouldBe(left + right);
    }

    [Fact]
    public void N16_Picking_a_part_sets_it_again_clears_it_and_Esc_clears_it()
    {
        var host = Host();
        host.Run("var a = N.pickPart(s0, 'description'); var b = N.pickPart(a, 'description'); var c = N.escape(a);");
        host.Eval("a.part").GetString().ShouldBe("description");
        host.Eval("b.part").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        host.Eval("c.part").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public void N17_No_function_changes_its_input()
    {
        var host = Host();
        host.Run("""
            var base = N.focus(N.pickPart(N.pickRole(N.toggleKind(N.follow(s0, 'defined'), 'runs'), 'dev'), 'description'), { zoom: 1, left: 2, top: 3 });
            var before = JSON.stringify(base);
            var calls = [
              function (s) { return N.selectType(s, 'task'); }, function (s) { return N.selectType(s, null); },
              function (s) { return N.follow(s, 'x'); }, function (s) { return N.back(s); },
              function (s) { return N.focus(s, { zoom: 1, left: 0, top: 0 }); }, function (s) { return N.escape(s); },
              function (s) { return N.key(s, 'ArrowRight', false, 'y'); }, function (s) { return N.key(s, 'ArrowLeft', false); },
              function (s) { return N.pickMove(s, 'm'); }, function (s) { return N.pickRole(s, 'qa'); },
              function (s) { return N.showAllRoles(s); }, function (s) { return N.pickPart(s, 'p'); },
              function (s) { return N.toggleKind(s, 'creates'); }, function (s) { return N.expandAll(s, ['story']); },
              function (s) { return N.collapseAll(s); } ];
            var unchanged = calls.every(function (f) { f(base); return JSON.stringify(base) === before; });
            """);
        host.Eval("unchanged").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public void N18_Selecting_a_type_after_following_leaves_nothing_to_go_back_to()
    {
        var host = Host();
        host.Run("var a = N.selectType(N.follow(N.follow(s0, 'a'), 'b'), 'story'); var b = N.back(a);");
        host.Eval("a.back.length").GetInt32().ShouldBe(0);
        host.Eval("JSON.stringify(b) === JSON.stringify(a)").GetBoolean().ShouldBeTrue();
    }
}
