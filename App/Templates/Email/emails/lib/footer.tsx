import { color, font } from './theme';

interface BrandFooterProps {
  supportEmail?: string;
  whatsappUrl?: string;
  telegramUrl?: string;
  baseUrl?: string;
  brandName?: string;
  userEmail?: string;
}

// Handlebars flags set by zinc (hasWhatsApp / hasTelegram / hasSupportEmail / hasContact):
// a contact channel whose Brand setting is still a placeholder is left out, so no email
// ever points at a fake number or address.
const IF = (flag: string) => `{{#if ${flag}}}`;
const END = '{{/if}}';

const contactButton = (href: string, label: string, bg: string, fg: string) => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '0 0 8px 0' }}>
    <tbody>
      <tr>
        <td
          align="center"
          bgcolor={bg}
          style={{ backgroundColor: bg, borderRadius: '8px', textAlign: 'center', padding: '11px 16px' }}
        >
          <a
            href={href}
            style={{
              display: 'block',
              color: fg,
              fontFamily: font.body,
              fontSize: '15px',
              lineHeight: '22px',
              fontWeight: 700,
              textDecoration: 'none',
            }}
          >
            {label}
          </a>
        </td>
      </tr>
    </tbody>
  </table>
);

const legalLink = (href: string, label: string) => (
  <a
    href={href}
    style={{
      display: 'inline-block',
      padding: '8px 10px',
      color: color.onBlock,
      textDecoration: 'underline',
      fontSize: '13px',
      lineHeight: '20px',
    }}
  >
    {label}
  </a>
);

const small = (extra: object = {}) => ({
  margin: 0,
  color: color.grey,
  fontFamily: font.body,
  fontSize: '12px',
  lineHeight: '19px',
  ...extra,
});

export const BrandFooter = ({
  supportEmail,
  whatsappUrl,
  telegramUrl,
  baseUrl,
  brandName,
  userEmail,
}: BrandFooterProps = {}) => {
  const bg = { backgroundColor: color.block, color: color.onBlock } as const;
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
      <tbody>
        <tr>
          <td
            align="center"
            bgcolor={color.block}
            className="px"
            style={{ ...bg, padding: '40px 24px 8px 24px', textAlign: 'center' }}
          >
            <h2
              style={{
                margin: '0 0 8px 0',
                fontFamily: font.heading,
                fontSize: '22px',
                lineHeight: '28px',
                fontWeight: 700,
                color: color.onBlock,
              }}
            >
              Need Help?
            </h2>
            <p
              style={{
                margin: '0 0 24px 0',
                color: color.grey,
                fontFamily: font.body,
                fontSize: '14px',
                lineHeight: '22px',
              }}
            >
              {'{{#if hasContact}}'}Our team is here to assist you{'{{else}}'}Visit {brandName} for help with your
              account.
              {END}
            </p>

            <div>
              {'{{#if hasContact}}'}
              <table
                role="presentation"
                width="100%"
                cellPadding={0}
                cellSpacing={0}
                style={{ maxWidth: '380px', margin: '0 auto' }}
              >
                <tbody>
                  <tr>
                    <td
                      align="center"
                      bgcolor={color.sea}
                      style={{
                        backgroundColor: color.sea,
                        border: '1px solid #4f5a72',
                        borderRadius: '12px',
                        padding: '20px',
                        textAlign: 'center',
                      }}
                    >
                      {IF('hasWhatsApp')}
                      {contactButton(whatsappUrl ?? '', '💬 WhatsApp Us', '#25d366', '#0b1a3a')}
                      {END}
                      {IF('hasTelegram')}
                      {contactButton(telegramUrl ?? '', '✈️ Telegram', '#2aabee', '#0b1a3a')}
                      {END}
                      {IF('hasSupportEmail')}
                      <p
                        style={small({
                          margin: '12px 0 4px 0',
                          textTransform: 'uppercase',
                          letterSpacing: '0.5px',
                          fontWeight: 700,
                        })}
                      >
                        Email Support
                      </p>
                      <a
                        href={`mailto:${supportEmail}`}
                        style={{
                          color: color.onBlock,
                          fontFamily: font.body,
                          fontSize: '15px',
                          lineHeight: '22px',
                          fontWeight: 600,
                          textDecoration: 'underline',
                        }}
                      >
                        {supportEmail}
                      </a>
                      {END}
                    </td>
                  </tr>
                </tbody>
              </table>
              {'{{else}}'}
              <table
                role="presentation"
                width="100%"
                cellPadding={0}
                cellSpacing={0}
                style={{ maxWidth: '380px', margin: '0 auto' }}
              >
                <tbody>
                  <tr>
                    <td
                      align="center"
                      bgcolor={color.sea}
                      style={{
                        backgroundColor: color.sea,
                        border: '1px solid #4f5a72',
                        borderRadius: '12px',
                        padding: '20px',
                        textAlign: 'center',
                      }}
                    >
                      {contactButton(baseUrl ?? '', `Visit ${brandName}`, color.coral, color.onCoral)}
                    </td>
                  </tr>
                </tbody>
              </table>
              {END}
            </div>

            <p style={{ margin: '24px 0 16px 0', textAlign: 'center' }}>
              {legalLink(`${baseUrl}/policy`, 'Policies')}
              {legalLink(`${baseUrl}/privacy`, 'Privacy')}
              {legalLink(`${baseUrl}/terms`, 'Terms')}
            </p>

            <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
              <tbody>
                <tr>
                  <td
                    align="center"
                    bgcolor={color.block}
                    style={{ ...bg, borderTop: '1px solid #4f5a72', paddingTop: '24px', textAlign: 'center' }}
                  >
                    <p style={small()}>
                      <strong style={{ color: color.onBlock, textTransform: 'uppercase' }}>{brandName}</strong>
                      <br />
                      60 Paya Lebar Road, #07-54
                      <br />
                      Paya Lebar Square, Singapore 409051
                    </p>
                  </td>
                </tr>
              </tbody>
            </table>
          </td>
        </tr>
        <tr>
          <td
            align="center"
            bgcolor={color.block}
            className="px"
            style={{ ...bg, padding: '16px 24px 24px 24px', textAlign: 'center', borderRadius: '0 0 14px 14px' }}
          >
            <p style={small({ fontSize: '11px', lineHeight: '18px' })}>
              © {new Date().getFullYear()} {brandName}. All rights reserved.
              <br />
              This email was sent to <span style={{ color: color.onBlock }}>{userEmail}</span>
            </p>
          </td>
        </tr>
      </tbody>
    </table>
  );
};
