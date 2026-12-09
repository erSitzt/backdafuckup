---
audience: [administrator]
group: administration
order: 50
translated-from: ca65140aa657
---
# Einstellungen

**Administration → Settings** enthält Einstellungen des ganzen Servers, die Sie in der Konsole ändern: die Anmeldung
über Active Directory, die Anmeldung über einen Identity Provider, die Datenpfad-Zahlen von Sessions, den Export des
Schlüsselbunds des Servers, die Schlüssel von Tape-Pools und Repositories und die Suche nach neuen Versionen. Sie
brauchen die Rolle Administrator.

Die Benutzer selbst, ihre Rollen und die Objektgruppen stehen unter **Users & Roles** (siehe
[Benutzer, Rollen und Anmeldung](users-and-roles.md)). Einstellungen, die der Server beim Start liest, etwa Ports,
Limits und den NFS-Server für Instant Recovery, stehen in seiner Konfigurationsdatei (siehe die
[Konfigurationsreferenz](configuration.md)).

## Anmeldung über Active Directory {#active-directory-sign-in}

Über den Reiter **Active Directory sign-in** melden sich Konten Ihrer Domäne mit ihrem Windows-Passwort an und
bekommen ihre Rollen aus Verzeichnisgruppen. Der Reiter zeigt **(on)**, solange diese Anmeldung an ist.

Er enthält die **Domain**, die **Domain controllers**, die **Encryption**, einen **Base DN**, einen **Lookup account**,
eine Gruppe für jede Rolle, die Verzeichnisgruppen, die **Roles on object groups** geben, die gepinnten Schlüssel der
Domain Controller und einen **Test** von allem.

Die Schritte stehen in [Anmeldung über Active Directory](users-and-roles.md#sign-in-through-active-directory).

## Anmeldung über einen Identity Provider {#identity-provider-sign-in}

Der Reiter **Identity provider sign-in** fügt der Anmeldeseite einen Knopf **Sign in with …** für einen
OpenID-Connect-Provider wie Entra ID oder Keycloak hinzu und gibt den Benutzern ihre Rollen aus einem Claim. Der
Reiter zeigt **(on)**, solange diese Anmeldung an ist.

Er zeigt die Callback-URL, die Sie beim Provider registrieren, und enthält den Text des Knopfs, die **Authority**, die
**Client id** und das **Client secret**, den **Role claim**, einen Claim-Wert für jede Rolle, die Werte, die
**Roles on object groups** geben, und einen **Test**.

Die Schritte stehen in
[Anmeldung über einen Identity Provider](users-and-roles.md#sign-in-through-an-identity-provider).

## Datenpfad-Zahlen {#data-path-numbers}

Eine Session zeigt den Weg, den ihre Daten nehmen: die Quellen, die sie liest, die Backup-Proxys, diesen Server, die
Repositories, Buckets und Tape-Laufwerke, mit den Bytes und dem durchschnittlichen Durchsatz jeder Strecke und den
Netzwerkschnittstellen, die er nutzt. Die Zahlen kommen aus Zählern, die die Sessions ohnehin führen. Ein Update alle
30 Sekunden deckt alle laufenden Sessions ab, und es wird nur an Konsolen gesendet, die die Session offen haben.

Um die Zahlen auszuschalten:

1. Öffnen Sie **Administration → Settings** und den Reiter **Sessions**.
2. Schalten Sie unter **Data path numbers** **Recorded** aus.

Sessions, die von da an starten, zeigen ihren Weg ohne Zahlen: Für sie wird nichts gezählt, gemessen, nachgeschlagen
oder gesendet. Der Reiter zeigt **(data path off)**, solange die Zahlen aus sind. Schalten Sie **Recorded** wieder ein,
um sie für neue Sessions aufzuzeichnen.

Die Kosten der Updates sind eine eigene Metrik (siehe [Monitoring mit Prometheus](monitoring.md)).

## Schlüsselbund {#key-ring}

Der Reiter **Key ring** exportiert den Schlüsselbund des Servers in eine mit einer Passphrase verschlüsselte Datei und
zeigt, ob der letzte Export noch jeden Schlüssel enthält. Siehe
[Den Schlüsselbund exportieren](server.md#export-the-key-ring).

## Schlüssel {#keys}

Der Reiter **Keys** enthält die Schlüssel, die Tape-Pools und Repositories verschlüsseln: einen Schlüssel anlegen, seine
Schlüsseldatei einmal herunterladen und den Schlüssel eines anderen Servers hinzufügen. Siehe [Schlüssel](keys.md).

## Updates {#updates}

Ein Release-Build des Servers sucht nach neuen Versionen: Zwei Minuten nach seinem Start und dann alle 6 Stunden fragt
er GitHub nach dem neuesten Release des Repositorys `erSitzt/backdafuckup`. Die Anfrage enthält nur den Namen des
Programms und geht über die Proxy-Einstellungen des Servers. Vorabversionen (Prereleases) bleiben außen vor.

Ist eine neuere Version veröffentlicht, sehen Administratoren in der oberen Leiste **Version … available**, und
**About** zeigt sie allen Benutzern, mit ihren Release Notes und einem Link zum Download. Der Server installiert nie
selbst etwas: Ein Neustart unterbricht laufende Sessions, darum aktualisieren Sie, wenn es Ihnen passt (siehe
[Den Server aktualisieren](server.md#update-the-server)).

Der Reiter **Updates** enthält die Einstellungen:
- **Look for new versions on GitHub** schaltet die Suche ein oder aus. Der Reiter zeigt **(off)**, solange sie aus ist.
- **Repository (owner/name)** ist das GitHub-Repository, das gefragt wird, zum Beispiel ein eigener Fork. **Save**
  speichert es.
- Darunter: die letzte Prüfung und ihr Ergebnis, und **Check now**.

**Check now**, hier oder auf **About**, fragt sofort, auch wenn die Suche aus ist. Ein Server, der aus dem Quellcode gebaut wurde,
ist ein Entwicklungs-Build: Er sucht nicht von selbst und bietet kein Update an. Ist GitHub nicht erreichbar, nennt
**About** den Grund und behält das zuvor gefundene Release. Prüft ein Proxy in Ihrem Netz HTTPS, braucht der Computer
des Servers das Stammzertifikat dieses Proxys unter seinen vertrauenswürdigen Stammzertifikaten; sonst meldet die Suche
ein nicht vertrauenswürdiges Zertifikat.

## Weitere Einstellungen {#other-settings}

Einige Einstellungen des ganzen Servers stehen auf den Seiten, zu denen sie gehören:

| Einstellung | Wo |
|---|---|
| Die Adresse, unter der Gast-Agenten, Backup-Proxys, Tape-Agenten und Mover-Pods den Server erreichen | **Backup Infrastructure → Guest Agents**, **Settings** |
| Die Registry und das Mover-Image für Kubernetes-Cluster | **Sources → Kubernetes Clusters**, **Mover image** |
| Konten, die der Server in VMs und für SQL Server verwendet | **Administration → Credentials** |
| Das Home-Layout jedes Benutzers, der kein eigenes hat | **Home**, **Customize**, **Default for everyone (users who have no layout of their own)** |
| Ihr eigenes Passwort | Ihr Name in der oberen Leiste, **Your Account** |
| Ports, das Zertifikat des Servers, Limits paralleler Sessions, der NFS-Server für Instant Recovery | Die Konfigurationsdatei (siehe die [Konfigurationsreferenz](configuration.md)) |
