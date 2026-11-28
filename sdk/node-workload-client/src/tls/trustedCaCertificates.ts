import * as tls from 'node:tls';
import { CaCertificateError, readCaCertificates } from './caCertificate.js';

export { CaCertificateError, readCaCertificates };

export function applyTrustedCaCertificates(value = process.env.REEVE_TRUSTED_CA_CERTIFICATES): void {
  if (value === undefined || value.trim() === '') return;

  const certificates = readCaCertificates(value);
  const getCertificates = tls.getCACertificates;
  const setCertificates = tls.setDefaultCACertificates;
  if (typeof getCertificates !== 'function' || typeof setCertificates !== 'function') {
    throw new CaCertificateError('Applying REEVE_TRUSTED_CA_CERTIFICATES requires a newer Node.js version');
  }

  const defaults = getCertificates.call(tls, 'default');
  setCertificates.call(tls, [...defaults, ...certificates]);
}
