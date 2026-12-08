# Release signing certificate

The public certificate (`*.cer`, named by its SHA-1 thumbprint) whose key signs releases: the setup, the server's
programs, the guest agent and the proxy agent. The private key never belongs in the repository; the release workflow
reads it from the secrets `SIGNING_CERT_PFX` (the PFX file as Base64) and `SIGNING_CERT_PASSWORD`.

The workflow refuses to sign with any certificate that is not here. Without the secrets, it builds unsigned.

To change the certificate, add the new `.cer` here and remove the old one in the same commit as the new secrets.
