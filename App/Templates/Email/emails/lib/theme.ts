// SnatcherSeal email theme. Values mirror argon's "seal" palette (src/app/palettes.css)
// and the Logto sign-in emails (nitrite.infra lithium/provisioner/email-templates.ts),
// so every email the customer receives looks like one product.
//
// Rules for everything in this folder:
//  - layout in tables, every style inline (class names are ONLY for dark-mode and mobile overrides)
//  - every cell that holds text also sets its own background AND text colour, so nothing
//    can vanish when a client inverts colours
//  - no web-font dependency: Figtree / Bricolage Grotesque are used when installed and
//    fall back to system fonts, so layout never depends on them

export const color = {
  paper: '#fbf5ec',
  card: '#fffdf9',
  ink: '#0b1a3a',
  inkSoft: '#4f5a72',
  line: '#e5ddcf',
  lineStrong: '#c5cad3',
  sea: '#15295a',
  seaSoft: '#e4e8f1',
  block: '#0b1a3a',
  onBlock: '#fbf3e6',
  cream: '#fbf5ec',
  coral: '#f26b5b',
  coralDeep: '#c44a3c',
  onCoral: '#0b1a3a',
  grey: '#c5cad3',
  link: '#15295a',
} as const;

export const font = {
  body: "Figtree, system-ui, -apple-system, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif",
  heading: "'Bricolage Grotesque', Figtree, system-ui, -apple-system, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif",
  mono: "Consolas, 'Liberation Mono', Menlo, monospace",
} as const;

// Panels (notice boxes) and status badges. Light values from argon's seal palette,
// dark values from its .dark palette.
export type Tone = 'info' | 'success' | 'warning' | 'danger' | 'sky';

export const tones: Record<Tone, { bg: string; ink: string; line: string; dbg: string; dink: string; dline: string }> =
  {
    info: { bg: '#e4e8f1', ink: '#15295a', line: '#c5cad3', dbg: '#1b2a49', dink: '#d9dee8', dline: '#33446a' },
    success: { bg: '#dcf0e2', ink: '#1b5636', line: '#9fd3b2', dbg: '#163628', dink: '#a7e7c2', dline: '#2c5a41' },
    warning: { bg: '#fbedc9', ink: '#6f4a06', line: '#ecce86', dbg: '#3a2f12', dink: '#f6de9c', dline: '#5e4c1c' },
    danger: { bg: '#fbe0da', ink: '#8a2216', line: '#efb1a6', dbg: '#3f1d18', dink: '#ffbbb0', dline: '#6a3028' },
    sky: { bg: '#dbf2fa', ink: '#075a78', line: '#a5d8ea', dbg: '#0f3346', dink: '#aee9fb', dline: '#1f5670' },
  };

// Dark-mode overrides. Apple Mail and most mobile clients honour prefers-color-scheme;
// Outlook.com / Outlook apps use the [data-ogsc] (text) and [data-ogsb] (background)
// attributes; Gmail applies its own inversion, which the always-explicit colours survive.
const dark = {
  page: '#0a1428',
  card: '#101c35',
  ink: '#f7f0e3',
  soft: '#a9b3c7',
  line: '#33446a',
  rule: '#22304d',
  link: '#d9dee8',
};

export const darkModeCss = (() => {
  const bg: [string, string][] = [
    ['dm-page', dark.page],
    ['dm-card', dark.card],
    ['dm-btn2', '#172a55'],
    ...Object.entries(tones).map(([t, v]) => [`dm-bg-${t}`, v.dbg] as [string, string]),
  ];
  const fg: [string, string][] = [
    ['dm-ink', dark.ink],
    ['dm-btn2t', '#f7f0e3'],
    ['dm-soft', dark.soft],
    ['dm-link', dark.link],
    ...Object.entries(tones).map(([t, v]) => [`dm-fg-${t}`, v.dink] as [string, string]),
  ];
  const border: [string, string][] = [
    ['dm-line', dark.line],
    ['dm-btn2b', '#c5cad3'],
    ['dm-rule', dark.rule],
    ...Object.entries(tones).map(([t, v]) => [`dm-bd-${t}`, v.dline] as [string, string]),
  ];
  const media = [
    ...bg.map(([c, v]) => `.${c}{background-color:${v}!important}`),
    ...fg.map(([c, v]) => `.${c}{color:${v}!important}`),
    ...border.map(([c, v]) => `.${c}{border-color:${v}!important}`),
  ].join('\n');
  const ogsb = bg.map(([c, v]) => `[data-ogsb] .${c}{background-color:${v}!important}`).join('\n');
  const ogsc = [
    ...fg.map(([c, v]) => `[data-ogsc] .${c}{color:${v}!important}`),
    ...border.map(([c, v]) => `[data-ogsc] .${c}{border-color:${v}!important}`),
  ].join('\n');
  return `@media (prefers-color-scheme: dark){\n${media}\n}\n${ogsb}\n${ogsc}`;
})();

export const mobileCss = `
@media only screen and (max-width: 600px){
  .px{padding-left:20px!important;padding-right:20px!important}
  .shell{padding:12px 8px!important}
  .h1{font-size:25px!important;line-height:31px!important}
  .lead{font-size:17px!important;line-height:28px!important}
  .stack{display:block!important;width:100%!important;padding-left:0!important;padding-right:0!important;padding-bottom:8px!important}
  .stack-label{padding-bottom:0!important}
  .btn-wide{width:100%!important}
  .btn-wide a{display:block!important}
}
`;
