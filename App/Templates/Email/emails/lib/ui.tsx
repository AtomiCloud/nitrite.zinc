import type { CSSProperties, ReactNode } from 'react';
import { color, font, tones, type Tone } from './theme';

// Small email-safe building blocks: tables and inline styles only.

const cx = (...c: (string | undefined | false)[]) => c.filter(Boolean).join(' ');

export const H1 = ({ children }: { children: ReactNode }) => (
  <h1
    className="h1 dm-ink"
    style={{
      margin: '0 0 20px 0',
      fontFamily: font.heading,
      fontSize: '30px',
      lineHeight: '36px',
      fontWeight: 800,
      letterSpacing: '-0.5px',
      color: color.ink,
    }}
  >
    {children}
  </h1>
);

export const H3 = ({ children, tone }: { children: ReactNode; tone?: Tone }) => (
  <h3
    className={tone ? `dm-fg-${tone}` : 'dm-ink'}
    style={{
      margin: '0 0 12px 0',
      fontFamily: font.heading,
      fontSize: '19px',
      lineHeight: '26px',
      fontWeight: 700,
      color: tone ? tones[tone].ink : color.ink,
    }}
  >
    {children}
  </h3>
);

// Main paragraph: the 18px lead style used for every body paragraph.
export const P = ({ children, style }: { children: ReactNode; style?: CSSProperties }) => (
  <p
    className="lead dm-ink"
    style={{
      margin: '0 0 24px 0',
      fontSize: '18px',
      lineHeight: '30px',
      fontWeight: 500,
      color: color.ink,
      ...style,
    }}
  >
    {children}
  </p>
);

// Supporting text: 14px, softer colour.
export const Small = ({ children, style }: { children: ReactNode; style?: CSSProperties }) => (
  <p
    className="dm-soft"
    style={{
      margin: '0 0 24px 0',
      fontSize: '14px',
      lineHeight: '23px',
      color: color.inkSoft,
      ...style,
    }}
  >
    {children}
  </p>
);

export const Rule = () => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '4px 0 20px 0' }}>
    <tbody>
      <tr>
        <td
          className="dm-rule"
          height={1}
          style={{ height: '1px', lineHeight: '1px', fontSize: '1px', borderTop: `1px solid ${color.line}` }}
        >
          &nbsp;
        </td>
      </tr>
    </tbody>
  </table>
);

// A tinted notice box. Colours are explicit on the cell so inversion cannot hide text.
export const Panel = ({ tone = 'info', title, children }: { tone?: Tone; title?: ReactNode; children: ReactNode }) => {
  const t = tones[tone];
  return (
    <table
      role="presentation"
      width="100%"
      cellPadding={0}
      cellSpacing={0}
      style={{ margin: '0 0 24px 0', borderCollapse: 'separate' }}
    >
      <tbody>
        <tr>
          <td
            className={cx('px-panel', `dm-bg-${tone}`, `dm-bd-${tone}`, `dm-fg-${tone}`)}
            bgcolor={t.bg}
            style={{
              backgroundColor: t.bg,
              color: t.ink,
              border: `1px solid ${t.line}`,
              borderRadius: '16px',
              padding: '22px 24px',
              fontSize: '15px',
              lineHeight: '25px',
              fontFamily: font.body,
            }}
          >
            {title && <H3 tone={tone}>{title}</H3>}
            <div className={`dm-fg-${tone}`} style={{ color: t.ink, fontSize: '15px', lineHeight: '25px', margin: 0 }}>
              {children}
            </div>
          </td>
        </tr>
      </tbody>
    </table>
  );
};

// onPanel: the badge sits inside a tinted panel of the same tone, so it gets a card-coloured
// fill and a border to stay visible.
export const Badge = ({ tone, children, onPanel }: { tone: Tone; children: ReactNode; onPanel?: boolean }) => {
  const t = tones[tone];
  return (
    <span
      className={cx(onPanel ? 'dm-card' : `dm-bg-${tone}`, `dm-fg-${tone}`, onPanel && `dm-bd-${tone}`)}
      style={{
        display: 'inline-block',
        backgroundColor: onPanel ? color.card : t.bg,
        border: onPanel ? `1px solid ${t.line}` : undefined,
        color: t.ink,
        borderRadius: '999px',
        padding: '3px 12px',
        fontSize: '12px',
        lineHeight: '18px',
        fontWeight: 700,
        letterSpacing: '0.6px',
        textTransform: 'uppercase',
      }}
    >
      {children}
    </span>
  );
};

const esc = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

// Bulletproof button. Outlook desktop gets a VML rounded rectangle (it cannot pad or
// round an <a>); every other client gets a padded link inside a coloured cell.
// Handlebars markers in href/text pass through untouched.
export const Button = ({
  href,
  text,
  variant = 'primary',
  emoji,
}: {
  href: string;
  text: string;
  variant?: 'primary' | 'secondary';
  emoji?: string;
}) => {
  const primary = variant === 'primary';
  const bg = primary ? color.coral : color.sea;
  const fg = primary ? color.onCoral : color.cream;
  const border = color.ink;
  const label = `${emoji ? `${emoji} ` : ''}${text}`;
  // rough width for the Outlook VML box (it cannot size to its text)
  const width = Math.min(520, Math.max(220, label.length * 11 + 64));
  const aClass = primary ? '' : 'dm-btn2t';
  const tdClass = primary ? '' : 'dm-btn2 dm-btn2b';
  const html =
    `<!--[if mso]><v:roundrect xmlns:v="urn:schemas-microsoft-com:vml" xmlns:w="urn:schemas-microsoft-com:office:word" href="${esc(href)}" style="height:54px;v-text-anchor:middle;width:${width}px" arcsize="22%" strokecolor="${border}" strokeweight="2px" fillcolor="${bg}"><w:anchorlock/><center style="color:${fg};font-family:Arial,Helvetica,sans-serif;font-size:17px;font-weight:bold">${esc(label)}</center></v:roundrect><![endif]-->` +
    `<!--[if !mso]><!--><a href="${esc(href)}" class="${aClass}" style="display:inline-block;padding:15px 28px;font-family:${esc(font.body)};font-size:17px;line-height:22px;font-weight:700;color:${fg};text-decoration:none;border-radius:12px">${esc(label)}</a><!--<![endif]-->`;
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '8px 0 24px 0' }}>
      <tbody>
        <tr>
          <td align="center">
            <table role="presentation" cellPadding={0} cellSpacing={0} className="btn-wide">
              <tbody>
                <tr>
                  <td
                    align="center"
                    bgcolor={bg}
                    className={tdClass}
                    style={{
                      backgroundColor: bg,
                      border: `2px solid ${border}`,
                      borderRadius: '12px',
                      textAlign: 'center',
                    }}
                    dangerouslySetInnerHTML={{ __html: html }}
                  />
                </tr>
              </tbody>
            </table>
          </td>
        </tr>
      </tbody>
    </table>
  );
};

export const A = ({ href, children }: { href: string; children: ReactNode }) => (
  <a className="dm-link" href={href} style={{ color: color.link, textDecoration: 'underline', fontWeight: 700 }}>
    {children}
  </a>
);

// Paper-coloured bordered block (the same look as the booking details card).
export const Card = ({ children }: { children: ReactNode }) => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '0 0 12px 0' }}>
    <tbody>
      <tr>
        <td
          bgcolor={color.paper}
          className="dm-page dm-line dm-ink"
          style={{
            backgroundColor: color.paper,
            color: color.ink,
            border: `1px solid ${color.lineStrong}`,
            borderRadius: '14px',
            padding: '14px 18px',
            fontFamily: font.body,
            fontSize: '15px',
            lineHeight: '24px',
          }}
        >
          {children}
        </td>
      </tr>
    </tbody>
  </table>
);

// Numbered list as a table (no ol/li styling that clients rewrite).
export const Steps = ({ items, tone = 'success' }: { items: ReactNode[]; tone?: Tone }) => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
    <tbody>
      {items.map((item, i) => (
        <tr key={i}>
          <td
            className={`dm-fg-${tone}`}
            valign="top"
            style={{
              width: '30px',
              padding: '0 0 10px 0',
              fontWeight: 800,
              fontSize: '17px',
              lineHeight: '25px',
              color: tones[tone].ink,
            }}
          >
            {i + 1}.
          </td>
          <td
            className={`dm-fg-${tone}`}
            valign="top"
            style={{
              padding: '0 0 10px 0',
              fontWeight: 600,
              fontSize: '15px',
              lineHeight: '25px',
              color: tones[tone].ink,
            }}
          >
            {item}
          </td>
        </tr>
      ))}
    </tbody>
  </table>
);

// "contact us at <support email>": while the support email is still a placeholder
// (hasSupportEmail false) the site address is shown instead, never a fake mailbox.
export const SupportContact = ({ supportEmail, baseUrl }: { supportEmail: string; baseUrl: string }) => (
  <>
    {'{{#if hasSupportEmail}}'}
    {supportEmail}
    {'{{else}}'}
    {baseUrl}
    {'{{/if}}'}
  </>
);

// Bullet list as a table so wrapped lines hang under the text, not under the bullet.
export const Bullets = ({ items, tone = 'info' }: { items: ReactNode[]; tone?: Tone }) => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
    <tbody>
      {items.map((item, i) => (
        <tr key={i}>
          <td
            className={`dm-fg-${tone}`}
            valign="top"
            style={{ width: '18px', padding: '0 0 6px 0', color: tones[tone].ink }}
          >
            •
          </td>
          <td className={`dm-fg-${tone}`} valign="top" style={{ padding: '0 0 6px 0', color: tones[tone].ink }}>
            {item}
          </td>
        </tr>
      ))}
    </tbody>
  </table>
);
