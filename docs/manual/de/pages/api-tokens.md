---
routes: [/api-tokens]
manual: api#create-an-api-token
translated-from: cb9d362efbd9
---
# API Tokens

Tokens, die Skripte und Werkzeuge statt Ihres Passworts verwenden. Ein Token handelt als Sie, mit Ihrer Rolle.

## Alle {#everyone}
- **New token** legt eines mit einem **Name**, seinem **Access** und seinem Ablauf (**Expires**) an. Kopieren Sie es
  sofort mit **Copy**: Es wird nicht wieder angezeigt.
- **Metrics only (Prometheus reads /metrics)** legt ein Token für Prometheus an, das die Metriken liest und sonst nichts.
- **Using a token** zeigt Beispielaufrufe mit der Adresse Ihres Servers.
- Der Lösch-Knopf stoppt ein Token sofort. Legen Sie ein Token je Skript an, damit Sie es einzeln löschen können.
