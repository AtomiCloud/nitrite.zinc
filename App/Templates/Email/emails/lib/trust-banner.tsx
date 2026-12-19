import { color, font, tones } from './theme';

const items = [
  { icon: '🎯', title: '99% Success Rate', note: 'Reliable bookings' },
  { icon: '📧', title: 'Instant Updates', note: 'Real-time notifications' },
  { icon: '💰', title: 'Money Back Guarantee', note: 'Full refund protection' },
  { icon: '🕐', title: '24/7 Support', note: 'Always here to help' },
];

const Item = ({ icon, title, note }: (typeof items)[number]) => (
  <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
    <tbody>
      <tr>
        <td
          bgcolor={color.card}
          className="dm-card dm-ink"
          style={{
            backgroundColor: color.card,
            color: color.ink,
            borderRadius: '10px',
            padding: '12px 14px',
            textAlign: 'left',
            fontFamily: font.body,
          }}
        >
          <table role="presentation" cellPadding={0} cellSpacing={0}>
            <tbody>
              <tr>
                <td
                  valign="middle"
                  style={{ width: '30px', fontSize: '20px', lineHeight: '24px', paddingRight: '10px' }}
                >
                  {icon}
                </td>
                <td valign="middle">
                  <div
                    className="dm-ink"
                    style={{ fontSize: '14px', lineHeight: '19px', fontWeight: 700, color: color.ink }}
                  >
                    {title}
                  </div>
                  <div className="dm-soft" style={{ fontSize: '12px', lineHeight: '17px', color: color.inkSoft }}>
                    {note}
                  </div>
                </td>
              </tr>
            </tbody>
          </table>
        </td>
      </tr>
    </tbody>
  </table>
);

// TODO(nitrite): review marketing claims below (success rate, guarantee) before launch.
// A real 2x2 table (no flex/grid); it stacks to one column on phones.
export const TrustBanner = ({ brandName }: { brandName: string }) => {
  const t = tones.info;
  return (
    <table role="presentation" width="100%" cellPadding={0} cellSpacing={0} style={{ margin: '40px 0 0 0' }}>
      <tbody>
        <tr>
          <td
            align="center"
            bgcolor={t.bg}
            className="dm-bg-info dm-bd-info dm-fg-info"
            style={{
              backgroundColor: t.bg,
              color: t.ink,
              border: `1px solid ${t.line}`,
              borderRadius: '16px',
              padding: '28px 20px',
              textAlign: 'center',
            }}
          >
            <h3
              className="dm-fg-info"
              style={{
                margin: '0 0 18px 0',
                fontFamily: font.heading,
                fontSize: '20px',
                lineHeight: '27px',
                fontWeight: 700,
                color: t.ink,
              }}
            >
              Why travelers choose {brandName}
            </h3>
            <table role="presentation" width="100%" cellPadding={0} cellSpacing={0}>
              <tbody>
                <tr>
                  <td className="stack" width="50%" valign="top" style={{ padding: '0 5px 10px 0' }}>
                    <Item {...items[0]!} />
                  </td>
                  <td className="stack" width="50%" valign="top" style={{ padding: '0 0 10px 5px' }}>
                    <Item {...items[1]!} />
                  </td>
                </tr>
                <tr>
                  <td className="stack" width="50%" valign="top" style={{ padding: '0 5px 0 0' }}>
                    <Item {...items[2]!} />
                  </td>
                  <td className="stack" width="50%" valign="top" style={{ padding: '0 0 0 5px' }}>
                    <Item {...items[3]!} />
                  </td>
                </tr>
              </tbody>
            </table>
          </td>
        </tr>
      </tbody>
    </table>
  );
};
