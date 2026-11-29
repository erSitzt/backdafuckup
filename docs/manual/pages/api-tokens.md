---
routes: [/api-tokens]
manual: api#create-an-api-token
---
# API tokens

Tokens that scripts and tools use instead of your password. A token acts as you, with your role.

## Everyone
- **New token** creates one with a **Name**, its **Access** and when it **Expires**. **Copy** it at once: it is not
  shown again.
- **Metrics only (Prometheus reads /metrics)** makes a token for Prometheus that reads the metrics and nothing else.
- **Using a token** shows example calls with your server's address.
- The delete button stops a token at once. Create one token per script, so that you can delete it on its own.
