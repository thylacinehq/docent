namespace Docent.Server;

internal static partial class DashboardPage
{
    // A bound register: warm paper by day, bottle-green ink by night. Each entry is a link on a chain
    // down the left margin; the chain turns to a dashed red line where it can no longer be trusted.
    private const string Style = """
        :root {
          color-scheme: light dark;
          --paper: light-dark(oklch(96.5% 0.012 85), oklch(19% 0.022 170));
          --leaf: light-dark(oklch(99% 0.006 85), oklch(23% 0.024 170));
          --ink: light-dark(oklch(24% 0.025 170), oklch(94% 0.014 95));
          --soft: light-dark(oklch(43% 0.022 170), oklch(76% 0.020 140));
          --rule: light-dark(oklch(82% 0.022 85), oklch(38% 0.028 170));
          --good: light-dark(oklch(44% 0.095 165), oklch(79% 0.115 162));
          --stop: light-dark(oklch(48% 0.170 32), oklch(74% 0.145 40));
          --stop-wash: light-dark(oklch(94% 0.032 40), oklch(27% 0.055 35));
          --warn: light-dark(oklch(50% 0.110 70), oklch(82% 0.120 80));
          --serif: "Iowan Old Style", "Palatino Linotype", Palatino, "Book Antiqua", P052, Georgia, serif;
          --mono: "Cascadia Mono", "JetBrains Mono", Consolas, "Adwaita Mono", ui-monospace, monospace;
          --text: clamp(1rem, 0.4rem + 0.95vw, 2.1rem);
          --small: calc(var(--text) * 0.82);
          --large: calc(var(--text) * 1.35);
          --huge: clamp(2.4rem, 0.8rem + 3.6vw, 6rem);
          --gap: clamp(1rem, 2.2vw, 2.75rem);
        }
        * { box-sizing: border-box; margin: 0; padding: 0; }
        body { background: var(--paper); color: var(--ink); font: var(--text)/1.45 var(--serif); padding: var(--gap) calc(var(--gap) * 1.5); }
        header { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 0.5em 2em; border-bottom: 3px double var(--rule); padding-bottom: 0.6em; }
        .mast { font-style: italic; color: var(--soft); }
        .mast b { font-style: normal; color: var(--ink); font-size: var(--large); margin-right: 0.4em; }
        .asof { font-size: var(--small); color: var(--soft); align-self: center; }
        .live { color: var(--good); font-weight: 700; margin-right: 0.3em; }
        .live::before { content: "● "; }
        .top { display: grid; grid-template-columns: minmax(0, 2.4fr) minmax(0, 1fr); gap: calc(var(--gap) * 1.5); margin-top: var(--gap); align-items: center; }
        .verdict { border-left: 0.35em solid var(--good); padding: 0.2em 0 0.2em var(--gap); }
        h1 { font-size: var(--huge); font-weight: 400; line-height: 1.02; letter-spacing: -0.015em; text-wrap: balance; }
        .verdict p { margin-top: 0.5em; max-width: 62em; color: var(--soft); }
        .fine { display: block; font-size: var(--small); }
        .empty .verdict { border-color: var(--rule); }
        .broken .verdict { background: var(--stop-wash); border-color: var(--stop); border-left-width: 0.8em; padding-block: var(--gap); padding-right: var(--gap); }
        .broken h1 { color: var(--stop); }
        .broken .verdict p { color: var(--ink); }
        .why { display: block; font-weight: 700; overflow-wrap: anywhere; }
        .tally { border-block: 1px solid var(--rule); }
        .tally p { display: grid; grid-template-columns: 2.2em minmax(0, 1fr); column-gap: 0.6em; align-items: center; font-size: var(--large); padding: 0.2em 0; }
        .tally p + p { border-top: 1px dotted var(--rule); }
        .tally strong { font-size: calc(var(--huge) * 0.55); font-weight: 400; line-height: 1; text-align: right; font-variant-numeric: lining-nums tabular-nums; grid-row: span 2; }
        .tally small { grid-column: 2; font-size: var(--small); color: var(--soft); }
        .tally .ran strong { color: var(--good); }
        .tally .no strong { color: var(--stop); }
        .tally .look strong { color: var(--soft); }
        main { display: grid; grid-template-columns: minmax(0, 2.4fr) minmax(0, 1fr); gap: calc(var(--gap) * 1.5); margin-top: var(--gap); align-items: start; }
        @media (max-width: 60rem) { main, .top { grid-template-columns: minmax(0, 1fr); } }
        h2 { font-size: var(--large); font-weight: 400; font-style: italic; margin-bottom: 0.7em; }
        ol, ul { list-style: none; }
        ol li { position: relative; padding: 0 0 1.3em 2.2em; }
        ol li::before { content: ""; position: absolute; left: 0.55em; top: 0.3em; bottom: -0.3em; border-left: 2px solid var(--rule); }
        ol li:last-child::before { bottom: auto; height: 1em; }
        ol li::after { content: ""; position: absolute; left: calc(0.55em - 0.4em + 1px); top: 0.3em; width: 0.8em; height: 0.8em; border-radius: 50%; border: 2px solid var(--good); background: var(--paper); }
        ol li.ran::after { background: var(--good); }
        ol li.look::after { border-color: var(--soft); width: 0.6em; height: 0.6em; left: calc(0.55em - 0.3em + 1px); top: 0.4em; }
        ol li.fail::after { border-color: var(--warn); background: var(--warn); }
        ol li.no::after { border-color: var(--stop); background: var(--stop); border-radius: 0; }
        ol li.unverified::before { border-left: 3px dashed var(--stop); }
        ol li.unverified::after { border-color: var(--stop); background: var(--paper); }
        .head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0.2em 0.9em; }
        .mark { font-variant-caps: all-small-caps; letter-spacing: 0.08em; font-size: var(--large); line-height: 1; min-width: 5.5em; color: var(--good); }
        .look .mark { color: var(--soft); }
        .fail .mark { color: var(--warn); }
        .no .mark { color: var(--paper); background: var(--stop); padding: 0.05em 0.45em 0.15em; min-width: 0; margin-right: 0.3em; }
        time { font-variant-numeric: tabular-nums; }
        time span, .who, .exact, .facts, .note, .none, dt { color: var(--soft); }
        time span, .who { font-size: var(--small); }
        .who { overflow-wrap: anywhere; }
        .flag { font-size: var(--small); font-weight: 700; color: var(--stop); border: 2px solid var(--stop); padding: 0 0.4em; }
        .say { font-size: var(--large); line-height: 1.3; margin-top: 0.3em; max-width: 36em; }
        .exact, .facts, .note, .none { font-size: var(--small); overflow-wrap: anywhere; }
        .did { overflow-wrap: anywhere; }
        .did span { color: var(--soft); font-size: var(--small); margin-left: 0.8em; }
        ol li.look { padding-bottom: 0.8em; }
        pre { font: calc(var(--text) * 0.8)/1.5 var(--mono); white-space: pre-wrap; overflow-wrap: anywhere; background: var(--leaf); border: 1px solid var(--rule); padding: 0.7em 0.9em; margin: 0.45em 0; unicode-bidi: isolate; }
        .no pre { border-color: var(--stop); }
        .facts { display: flex; flex-wrap: wrap; gap: 0 1.6em; }
        code { font: 0.82em var(--mono); overflow-wrap: anywhere; }
        aside { background: var(--leaf); border: 1px solid var(--rule); border-top: 0.35em solid var(--ink); padding: var(--gap); }
        h3 { display: flex; justify-content: space-between; align-items: baseline; font-size: var(--text); margin-top: 1.2em; border-bottom: 1px solid var(--rule); padding-bottom: 0.2em; }
        h3 span { font-size: var(--large); font-weight: 400; }
        aside ul { margin-top: 0.4em; }
        aside li { padding: 0.15em 0; }
        aside li b { font-weight: 700; }
        dl div { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 0 1em; padding: 0.25em 0; border-bottom: 1px dotted var(--rule); }
        dd { font-variant-numeric: tabular-nums; }
        aside > .note:last-child { margin-top: 1.2em; }
        @media print { main, .top { grid-template-columns: 1fr; } }
        """;
}
