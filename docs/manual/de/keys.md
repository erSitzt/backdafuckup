---
audience: [administrator]
group: administration
order: 16
translated-from: 20c6863e1d23
---
# Schlüssel

Eine Liste von Schlüsseln verschlüsselt sowohl [Tape-Pools](tape.md#encryption-and-keys) als auch
[verschlüsselte Repositories](repositories.md#encryption). Sie liegt unter **Administration → Settings**, Reiter
**Keys**. Um sie zu ändern, brauchen Sie die Rolle Administrator.

## Was ein Schlüssel schützt {#what-a-key-protects}

Ein Schlüssel entsteht aus einer Passphrase, die nie gespeichert wird. Der Server behält nur den daraus abgeleiteten
Schlüssel, geschützt durch seinen [Schlüsselbund](server.md#export-the-key-ring), und zeigt seinen Fingerabdruck, zum
Beispiel `3F2A-91C0-7B11-02DE`.

- Jedes Tape-Set und jedes Repository bekommt einen eigenen Schlüssel, abgeleitet aus dem Schlüssel und der Id des Sets
  oder des Repositorys.
- Ein Backup-Proxy, der ein verschlüsseltes Repository hält, bekommt nur den Schlüssel dieses Repositorys, nie den
  Schlüssel selbst, und behält ihn nur im Speicher.
- Agents auf Computern und in Kubernetes-Clustern bekommen keinen Schlüssel: Der Server oder der Proxy verschlüsselt,
  was sie senden.

> [!WARNING]
> Ohne die Passphrase oder die Schlüsseldatei lässt sich nichts lesen, was mit dem Schlüssel verschlüsselt ist, auch
> nicht von backdafuckup. Bewahren Sie beide sicher auf, getrennt vom Server, von den Tapes und von den Repositories.

## Einen Schlüssel anlegen {#create-a-key}

1. Öffnen Sie **Administration → Settings**, Reiter **Keys**, und wählen Sie **New key**.
2. Geben Sie einen **Key name** ein und die Passphrase (mindestens 12 Zeichen) unter **Passphrase** und noch einmal
   unter **Again**.
3. Wählen Sie **Create key**. Das Ableiten des Schlüssels dauert einige Sekunden.
4. Wählen Sie **Key file (once)** und bewahren Sie die Datei getrennt vom Server auf. Die Konsole bietet sie nur einmal
   an und warnt, solange die Datei eines Schlüssels nicht heruntergeladen wurde.

## Einen vorhandenen Schlüssel hinzufügen {#add-an-existing-key}

Tapes oder Repositories eines anderen Servers, oder nach einer verlorenen Datenbank, brauchen ihren Schlüssel wieder.
Wählen Sie **Existing key (tapes or repositories of another server, or after a lost database)** und geben Sie einen
**Key name** ein. Dann:

- fügen Sie den Inhalt der Schlüsseldatei ein, oder
- geben Sie die Passphrase ein. Der Server muss wissen, wie der Schlüssel entstanden ist: aus den Labels von Tapes, die
  hier gelesen wurden (mit **Read its label** oder einem Neuaufbau des Katalogs), oder aus einem verschlüsselten
  Repository, das Sie hier hinzuzufügen versucht haben. Ein solches Repository wird mit dem Fingerabdruck des
  Schlüssels abgelehnt, den es braucht, und der Reiter nennt diesen Fingerabdruck, bis der Schlüssel hinzugefügt ist.

Wählen Sie **Add key**. Fügen Sie dann das Repository erneut hinzu oder bauen Sie den Tape-Katalog neu auf.

## Einen Schlüssel entfernen {#remove-a-key}

Ein Schlüssel lässt sich nicht entfernen, solange ein Pool, ein behaltenes Set oder ein Repository ihn verwendet. Die
Liste zeigt, was jeden Schlüssel verwendet.
