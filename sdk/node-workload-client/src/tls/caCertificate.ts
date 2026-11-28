import { X509Certificate } from 'node:crypto';

const CERTIFICATE_BLOCK = /-----BEGIN CERTIFICATE-----([\s\S]*?)-----END CERTIFICATE-----/g;

export class CaCertificateError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'CaCertificateError';
  }
}

export function readCaCertificates(value: string): string[] {
  const normalized = value.replace(/\\n/g, '\n').replace(/\r/g, '');
  const blocks = [...normalized.matchAll(CERTIFICATE_BLOCK)];
  const remainder = normalized.replace(CERTIFICATE_BLOCK, '').trim();

  if (blocks.length === 0 || remainder.length > 0) {
    throw new CaCertificateError('REEVE_TRUSTED_CA_CERTIFICATES must contain only PEM certificates');
  }

  return blocks.map((block) => {
    const pem = `-----BEGIN CERTIFICATE-----\n${(block[1] ?? '').replace(/\s+/g, '')}\n-----END CERTIFICATE-----\n`;
    try {
      return new X509Certificate(pem).toString();
    } catch {
      throw new CaCertificateError('REEVE_TRUSTED_CA_CERTIFICATES contains an invalid PEM certificate');
    }
  });
}
