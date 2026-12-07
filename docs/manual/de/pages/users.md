---
routes: [/administration/users]
manual: users-and-roles#manage-users
translated-from: 80351b9995f3
---
# Users & Roles

Wer sich anmeldet und mit welcher Rolle, die Rollen auf Objektgruppen und die Objektgruppen selbst.

## Administrator {#administrator}
- **Add user** legt einen lokalen Benutzer mit einem Passwort und einer Rolle an. Benutzer aus Active Directory oder von
  einem Identity Provider erscheinen hier nach ihrer ersten Anmeldung.
- Die Spalte **Role** ändert die Rolle eines Benutzers. Das Menü des Benutzers (**⋮**) hat **Give a role on a group**,
  **Set a new password**, **Lock** und **Delete**.
- Unter **Object groups** sammelt **New group** VMs, Computer und SQL-Server-Instanzen von Hand oder über Regeln;
  **Preview** zeigt, was die Gruppe jetzt enthält.
- Der letzte lokale Administrator kann seine Rolle nicht verlieren und nicht gesperrt werden. Wenn jeder Administrator
  verloren ist, führen Sie `backdafuckup reset-admin <name>` auf dem Server-Host aus.
