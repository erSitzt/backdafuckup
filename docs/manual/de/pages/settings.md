---
routes: [/administration/settings]
manual: settings#active-directory-sign-in
translated-from: 471d5fe1eca1
---
# Settings

Einstellungen des ganzen Servers: Anmeldung über Active Directory oder einen Identity Provider, die Datenpfad-Zahlen von
Sessions, der Export des Schlüsselbunds, die Schlüssel von Tape-Pools und Repositories und die Suche nach neuen
Versionen.

## Administrator {#administrator}
- **Active Directory sign-in**: die Domäne, ihre Domain Controller und eine Gruppe je Rolle. Testen Sie es mit **Test**,
  bevor Sie es auf **On** schalten und **Save** wählen.
- **Identity provider sign-in**: Registrieren Sie die angezeigte Callback-URL bei Ihrem Provider, dann geben Sie die
  Authority, den Client und einen Claim-Wert je Rolle ein.
- **Roles on object groups** auf beiden Reitern gibt einer Verzeichnisgruppe oder einem Claim-Wert eine Rolle auf einer
  Objektgruppe, zum Beispiel SQL publisher für Entwickler.
- Auf **Sessions** schaltet **Recorded** die Datenpfad-Zahlen neuer Sessions ein oder aus.
- Auf **Key ring** speichert **Export** den Schlüsselbund als Datei, verschlüsselt mit Ihrer Passphrase. Exportieren
  Sie erneut, wenn der Reiter sagt, dass dem letzten Export ein Schlüssel fehlt.
- Auf **Keys** macht **Create key** einen Schlüssel aus einer Passphrase; laden Sie seine Datei mit **Key file (once)**
  herunter und bewahren Sie sie getrennt vom Server auf. **Existing key** fügt den Schlüssel von Tapes oder Repositories
  eines anderen Servers hinzu.
- Auf **Updates** schaltet **Look for new versions on GitHub** die Suche nach neuen Versionen ein oder aus;
  **Repository** nennt das GitHub-Repository, das gefragt wird.
