import { color, font } from './theme';

interface HeaderProps {
  baseUrl: string;
  brandName: string;
  tagline: string;
}

// Seal mark + wordmark on the navy band with the coral rule, same as the Logto emails.
// The mark is a small PNG (transparent, cream halo so it reads on navy AND when a client
// darkens things) served from the site: `${baseUrl}/brand/email/logo-128.png`.
// brandName / tagline come from zinc's `Brand` settings (Handlebars at send time).
export const BrandHeader = ({ baseUrl, brandName, tagline }: HeaderProps) => {
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
      <tbody>
        <tr>
          <td
            align="center"
            bgcolor={color.sea}
            className="px"
            style={{
              backgroundColor: color.sea,
              padding: '40px 24px 32px 24px',
              borderBottom: `6px solid ${color.coral}`,
              borderRadius: '14px 14px 0 0',
              textAlign: 'center',
            }}
          >
            <a href={baseUrl} style={{ display: 'inline-block', color: color.cream, textDecoration: 'none' }}>
              <img
                src={`${baseUrl}/brand/email/logo-128.png`}
                alt={brandName}
                width={64}
                height={60}
                style={{ display: 'block', margin: '0 auto 12px auto', width: '64px', height: '60px', border: 0 }}
              />
              <span
                style={{
                  fontFamily: font.heading,
                  fontSize: '34px',
                  lineHeight: '42px',
                  fontWeight: 800,
                  letterSpacing: '-1px',
                  color: color.cream,
                }}
              >
                {brandName}
              </span>
            </a>
            <p
              style={{
                margin: '10px 0 0 0',
                color: color.onBlock,
                fontSize: '17px',
                lineHeight: '25px',
                fontWeight: 500,
                fontFamily: font.body,
              }}
            >
              {tagline}
            </p>
          </td>
        </tr>
      </tbody>
    </table>
  );
};
