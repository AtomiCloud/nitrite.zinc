import type { ReactNode } from 'react';
import { Html, Head, Preview } from '@react-email/components';
import { BrandHeader } from './header';
import { BrandFooter } from './footer';
import { TrustBanner } from './trust-banner';
import { color, font, darkModeCss, mobileCss } from './theme';

export interface EmailLayoutProps {
  baseUrl: string;
  brandName: string;
  // kept for template compatibility: the mark is now served from `${baseUrl}/brand/email/`
  logoUrl?: string;
  tagline: string;
  whatsappUrl: string;
  telegramUrl: string;
  supportEmail: string;
  userEmail: string;
  subject: string;
  previewText: string;
  children: ReactNode;
}

export const EmailLayout = ({
  baseUrl,
  brandName,
  tagline,
  whatsappUrl,
  telegramUrl,
  supportEmail,
  subject,
  previewText,
  userEmail,
  children,
}: EmailLayoutProps) => {
  return (
    <Html lang="en" dir="ltr">
      <Head>
        <title>{subject}</title>
        <meta name="viewport" content="width=device-width, initial-scale=1.0" />
        <meta name="x-apple-disable-message-reformatting" />
        <meta name="format-detection" content="telephone=no,address=no,email=no,date=no,url=no" />
        <meta name="color-scheme" content="light dark" />
        <meta name="supported-color-schemes" content="light dark" />
        <style>{`:root{color-scheme:light dark;supported-color-schemes:light dark}
body,table,td,a{-webkit-text-size-adjust:100%;-ms-text-size-adjust:100%}
table,td{mso-table-lspace:0pt;mso-table-rspace:0pt}
img{-ms-interpolation-mode:bicubic}
${mobileCss}
${darkModeCss}`}</style>
      </Head>
      <body
        className="dm-page"
        style={{
          margin: 0,
          padding: 0,
          width: '100%',
          backgroundColor: color.paper,
          fontFamily: font.body,
          color: color.ink,
        }}
      >
        <Preview>{previewText}</Preview>
        <table
          role="presentation"
          width="100%"
          cellPadding={0}
          cellSpacing={0}
          bgcolor={color.paper}
          className="dm-page"
          style={{ width: '100%', backgroundColor: color.paper }}
        >
          <tbody>
            <tr>
              <td
                align="center"
                className="shell dm-page"
                bgcolor={color.paper}
                style={{ padding: '24px 8px', backgroundColor: color.paper }}
              >
                <div
                  dangerouslySetInnerHTML={{
                    __html:
                      '<!--[if mso]><table role="presentation" width="600" align="center" cellpadding="0" cellspacing="0"><tr><td><![endif]-->',
                  }}
                />
                <table
                  role="presentation"
                  width="100%"
                  cellPadding={0}
                  cellSpacing={0}
                  align="center"
                  bgcolor={color.card}
                  className="dm-card dm-line"
                  style={{
                    width: '100%',
                    maxWidth: '600px',
                    backgroundColor: color.card,
                    border: `2px solid ${color.ink}`,
                    borderRadius: '16px',
                    borderCollapse: 'separate',
                    borderSpacing: 0,
                    boxShadow: `6px 6px 0 ${color.ink}`,
                  }}
                >
                  <tbody>
                    <tr>
                      <td style={{ padding: 0 }}>
                        <BrandHeader baseUrl={baseUrl} brandName={brandName} tagline={tagline} />
                      </td>
                    </tr>
                    <tr>
                      <td
                        className="px dm-card dm-ink"
                        bgcolor={color.card}
                        style={{
                          padding: '40px 32px 32px 32px',
                          backgroundColor: color.card,
                          color: color.ink,
                          fontFamily: font.body,
                          fontSize: '16px',
                          lineHeight: '26px',
                        }}
                      >
                        {children}
                        <TrustBanner brandName={brandName} />
                      </td>
                    </tr>
                    <tr>
                      <td style={{ padding: 0 }}>
                        <BrandFooter
                          userEmail={userEmail}
                          baseUrl={baseUrl}
                          brandName={brandName}
                          whatsappUrl={whatsappUrl}
                          telegramUrl={telegramUrl}
                          supportEmail={supportEmail}
                        />
                      </td>
                    </tr>
                  </tbody>
                </table>
                <div dangerouslySetInnerHTML={{ __html: '<!--[if mso]></td></tr></table><![endif]-->' }} />
              </td>
            </tr>
          </tbody>
        </table>
      </body>
    </Html>
  );
};
