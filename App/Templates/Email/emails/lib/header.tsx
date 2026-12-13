import { Section, Row, Column, Text, Link, Img } from '@react-email/components';

interface HeaderProps {
  baseUrl: string;
  brandName: string;
  logoUrl: string;
  tagline: string;
}

// Brand name, logo and tagline all come from zinc's `Brand` settings block
// (substituted by Handlebars at send time), so nothing here is hard-coded.
export const BrandHeader = ({ baseUrl, brandName, logoUrl, tagline }: HeaderProps) => {
  return (
    <Section
      style={{
        background: 'linear-gradient(135deg, #1e3a5f 0%, #0f766e 100%)',
        padding: '64px 32px',
        textAlign: 'center' as const,
      }}
    >
      <Row>
        <Column>
          <Link
            href={baseUrl}
            style={{
              color: '#ffffff',
              textDecoration: 'none',
              display: 'inline-block',
              marginBottom: '12px',
            }}
          >
            <Img
              src={logoUrl}
              alt={brandName}
              width="64"
              height="64"
              style={{ display: 'block', margin: '0 auto 12px auto' }}
            />
            <span style={{ fontSize: '36px', fontWeight: 'bold' }}>{brandName}</span>
          </Link>
          <Text
            style={{
              color: '#ffffff',
              opacity: '0.95',
              fontSize: '18px',
              margin: '0',
              fontWeight: '500',
            }}
          >
            {tagline}
          </Text>
        </Column>
      </Row>
    </Section>
  );
};
