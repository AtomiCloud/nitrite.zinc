import { Button } from './ui';

interface CallToActionProps {
  href: string;
  text: string;
  emoji?: string;
  variant?: 'primary' | 'secondary';
}

// Primary = coral button; secondary = navy button (same two the Logto emails use).
export const CallToAction = ({ href, text, emoji, variant = 'primary' }: CallToActionProps) => (
  <Button href={href} text={text} emoji={emoji} variant={variant} />
);

interface TextCallToActionProps {
  href: string;
  text: string;
  emoji?: string;
}

export const TextCallToAction = ({ href, text, emoji }: TextCallToActionProps) => (
  <Button href={href} text={text} emoji={emoji} variant="secondary" />
);
