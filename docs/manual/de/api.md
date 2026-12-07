---
audience: [everyone]
group: administration
order: 60
translated-from: 35fda25ebbfd
---
# API und API-Tokens

Alles, was die Konsole tut, tut sie über die API des Servers. Skripte und Werkzeuge nutzen dieselbe API mit einem
[API-Token](glossary.md#api-token) statt eines Passworts. Dieses Kapitel ist für jeden, der solche Skripte schreibt, und
für Administratoren, die ein Monitoring einrichten.

Jeder angemeldete Benutzer kann sich unter **API Tokens** im Menü eigene API-Tokens anlegen. Ein Token handelt als sein
Benutzer, mit dessen Rolle.

## Die API-Referenz {#the-api-reference}

**Administration → API Reference** öffnet die Beschreibung jedes Endpunkts in einem neuen Reiter, mit seinen Parametern
und Antworten. Dafür brauchen Sie eine eigene Rolle (Read-only oder höher). Die maschinenlesbare Beschreibung liegt
unter `https://<server>:9555/openapi/v1.json`.

## Ein API-Token anlegen {#create-an-api-token}

1. Öffnen Sie **API Tokens** und wählen Sie **New token**.
2. Geben Sie einen **Name** ein: was das Token nutzt, zum Beispiel `nightly report` oder `monitoring`.
3. Wählen Sie unter **Access** den Zugriff:
   - **Full API access (acts as you)**: Das Token darf alles, was Sie in der Konsole dürfen.
   - **Metrics only (Prometheus reads /metrics)**: Das Token liest die Metriken und sonst nichts.
4. Wählen Sie, wann es abläuft (**Expires**): nach 30 Tagen, nach 90 Tagen, nach einem Jahr oder nie.
5. Wählen Sie **Create**.
6. Wählen Sie **Copy** und bewahren Sie das Token an einem sicheren Ort auf.

> [!IMPORTANT]
> Das Token (`bdfu_…`) wird nur einmal angezeigt. Der Server behält nur einen Hash davon und kann es nicht erneut
> anzeigen. Wenn Sie es verlieren, löschen Sie es und legen Sie ein neues an.

Legen Sie für jedes Skript und jedes Werkzeug ein eigenes Token an. Dann können Sie eines löschen, ohne die anderen
anzurühren.

- **Tokens werden nur in der Konsole angelegt**, angemeldet. Ein Token kann keine Tokens anlegen.
- **Active-Directory-Benutzer** bekommen Tokens nur, wenn ein Administrator für die Anmeldung über das Verzeichnis ein
  Lookup-Konto eingerichtet hat (siehe
  [Anmeldung über Active Directory](users-and-roles.md#sign-in-through-active-directory)).

## Ein Token verwenden {#use-a-token}

Senden Sie das Token im Header `Authorization` jeder Anfrage:

```bash
curl -H "Authorization: Bearer bdfu_…" https://backup01.example.com:9555/api/jobs
```

Um einen Job zu starten (mit der ID des Jobs aus der Liste der Jobs):

```bash
curl -X POST -H "Authorization: Bearer bdfu_…" -H "Content-Type: application/json" -d '{}' \
  https://backup01.example.com:9555/api/jobs/<job id>/run
```

Der Bereich **Using a token** unter der Liste Ihrer Tokens zeigt diese Beispiele mit der Adresse Ihres Servers.

- **Die Anfrage handelt als der Benutzer des Tokens**, mit der Rolle, die dieser Benutzer in dem Moment hat. Das Token
  eines Read-only-Benutzers liest, kann aber keinen Job starten. Das Token eines Benutzers mit einer Rolle auf einer
  [Objektgruppe](glossary.md#object-group) darf, was diese Rolle auf den Objekten der Gruppe erlaubt.
- **Anfragen mit einem Token brauchen keinen weiteren Header.** Anfragen aus einem Browser mit der Anmeldung der Konsole
  brauchen den Header `X-BDFU-Request: 1`, wenn sie etwas ändern; ein Token nie.
- **Das Zertifikat des Servers:** Hat der Server sein eigenes selbstsigniertes Zertifikat, geben Sie Ihrem Werkzeug
  dieses Zertifikat oder seinen Schlüssel als vertrauenswürdig vor, statt die Prüfung auszuschalten.

## Metrik-Tokens für Prometheus {#metrics-tokens-for-prometheus}

Ein Token mit **Metrics only (Prometheus reads /metrics)** liest `https://<server>:9555/metrics` und bekommt überall
sonst „forbidden“. Tragen Sie es in die Scrape-Konfiguration von Prometheus ein. Die Metriken nennen VMs, Jobs, Pools,
Speicher und Repositories. Wie Sie das Scrapen einrichten, steht in [Monitoring mit Prometheus](monitoring.md).

## Tokens ansehen und löschen {#see-and-delete-tokens}

Die Liste unter **API Tokens** zeigt Ihre eigenen Tokens: den **Name**, den Anfang des **Token**, wann es angelegt
wurde (**Created**), wann es abläuft (**Expires**) und wann und von welcher Adresse es zuletzt genutzt wurde
(**Last used**). Ein Token für Metriken ist mit **metrics only** markiert.

Um ein Token zu löschen, wählen Sie seinen Lösch-Knopf und bestätigen Sie. Skripte, die es nutzen, bekommen sofort
„unauthorized“.

Ein Token funktioniert auch nicht mehr, wenn:

- es abläuft;
- sein Benutzer gesperrt oder gelöscht wird;
- sein Benutzer sich über Active Directory oder einen Identity Provider anmeldet und sich seit 30 Tagen nicht an der
  Konsole angemeldet hat. Nach der nächsten Anmeldung funktioniert es wieder.

## Antworten, auf die Sie achten sollten {#answers-to-look-out-for}

| Antwort | Bedeutung | Was zu tun ist |
|---|---|---|
| 401 Unauthorized | Das Token ist unbekannt, gelöscht oder abgelaufen, oder sein Benutzer ist gesperrt oder hat sich zu lange nicht angemeldet. | Prüfen Sie das Token unter **API Tokens**; legen Sie bei Bedarf ein neues an. |
| 403 Forbidden | Der Benutzer des Tokens darf das nicht. Die Antwort nennt die nötige Rolle, zum Beispiel „Your role Read-only does not allow POST /api/jobs/{id:guid}/run; it needs Operator.“ Ein Metrik-Token bekommt das überall außer bei `/metrics`. | Verwenden Sie das Token eines Benutzers mit dieser Rolle, oder bitten Sie einen Administrator um die Rolle. |
| 429 Too Many Requests | Zu viele Anmeldeversuche von Ihrer Adresse. | Warten Sie eine Minute. |
