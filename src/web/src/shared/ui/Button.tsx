import type { ComponentProps } from 'react';
import { buttonClassName, type ButtonVariant } from './buttonStyles';

// `ComponentProps<'button'>` include `ref` (React 19: è una prop normale), così il focus si può gestire dall'esterno.
interface ButtonProps extends ComponentProps<'button'> {
  variant?: ButtonVariant;
}

/** Pulsante di base. Bersaglio di tocco di almeno 44 px (vedi `buttonClassName`). */
export function Button({ variant = 'primary', className, type = 'button', ...rest }: ButtonProps) {
  return <button type={type} className={buttonClassName(variant, className)} {...rest} />;
}
