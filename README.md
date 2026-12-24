# Push Notifications (Jellyfin-Plugin)

Push-Benachrichtigungen an die **JellyMax-/Streamyfin-App** und die **JellyTV-App**:

1. **Neue Folgen** von Serien, die du schaust, so wie bei Plex:
   > Du schaust NCIS bis S07E06. Zwei Wochen später kommt S07E07 auf den Server, und du bekommst
   > „NCIS – Neue Folge verfügbar: S07E07 – …“. Ein Tipp darauf öffnet die Folge.
2. **Seerr-Anfragen:** Wer in Seerr einen Film oder eine Staffel angefragt hat, bekommt eine
   Nachricht, sobald sie in Jellyfin verfügbar ist. Nur diese Person, nicht alle.
3. **Verlauf:** Auf der Einstellungsseite siehst du, wer wann welche Nachricht bekommen hat.
   Einträge werden nach 30 Tagen automatisch gelöscht.

* Ziel: **Jellyfin 12.0** (ABI `12.0.0.0`), **.NET 10**
* Benötigt: **JellyMax Core** (oder das offizielle Streamyfin-Plugin) und/oder das **JellyTV-Plugin** (gebaut gegen 0.8.0.0) auf dem
  Server, und die passende App mit erlaubten Benachrichtigungen. Für Anfragen: **Seerr**
  (Jellyseerr / Overseerr) mit API-Schlüssel.

> Früher hieß das Plugin **Next Episode Alerts**. Es hat dieselbe Plugin-ID, Jellyfin sieht es als
> Update. Einstellungen und das Gedächtnis „schon benachrichtigt“ werden beim ersten Start übernommen.
> Lösche danach den alten Ordner `NextEpisodeAlerts_*` aus dem `plugins`-Verzeichnis.

---

## Neue Folgen

1. Jellyfin meldet eine neue Folge. Das Plugin wartet die eingestellte Zeit (Standard 120 s), bis keine
   weitere Folge derselben Serie mehr dazukommt. Eine ganze Staffel wird so zu **einer** Nachricht.
2. Für jeden Benutzer prüft es:
   * Hat er schon eine Folge der Serie gesehen oder angefangen?
   * Modus **„auf dem aktuellen Stand“** (Standard): Zwischen seiner zuletzt gesehenen Folge und der
     neuen gibt es keine ungesehene ältere Folge. Wer erst in Staffel 3 ist, hört nichts von Staffel 7.
   * Modus **„irgendeine frühere Folge gesehen“**: Es reicht, dass er die Serie angefangen hat.
   * Optional: Hat er die Serie in den letzten *N* Tagen geschaut? (Standard 0 = egal, weil neue
     Staffeln und Anime-Pausen auch mal Jahre dauern). Mit Limit wird die erste Folge einer
     **neuen Staffel** trotzdem gemeldet (abschaltbar).
   * Er hat die neue Folge noch nicht gesehen, hat Zugriff darauf und wurde über sie noch nicht benachrichtigt.

## Seerr-Anfragen

Kommt ein Film oder eine Folge in Jellyfin an, fragt das Plugin Seerr nach der TMDB-ID:
`GET /api/v1/movie/{tmdbId}` bzw. `/api/v1/tv/{tmdbId}` liefert die Anfragen samt Anfragendem. Klappt
das nicht, durchsucht es die Anfrageliste (`/api/v1/request`). Abgelehnte Anfragen zählen nicht.

* **Film:** Jeder, der ihn angefragt hat, bekommt „Titel – Deine Anfrage ist jetzt verfügbar.“
  Ein Tipp öffnet in Streamyfin den Film.
* **Serie:** Einmal pro angefragter Staffel, sobald die ersten Folgen da sind: „Serie – Deine Anfrage
  ist jetzt verfügbar: Staffel 2“. Weitere Folgen meldet dann die Logik für neue Folgen.
* Wer eine Staffel angefragt hat **und** die Serie schaut, bekommt nur die Anfrage-Nachricht.
* Seerr-Benutzer werden über ihre **Jellyfin-Benutzer-ID** zugeordnet, sonst über den Namen.
* Hat ein neuer Film noch keine TMDB-ID (Metadaten fehlen noch), versucht es das Plugin bis zu 5-mal erneut.
* Ein Webhook in Seerr ist **nicht** nötig. Den eigenen Seerr-Webhook an Streamyfin oder JellyTV für
  „Media Available“ solltest du ausschalten, sonst kommen Nachrichten doppelt.

## Apps

### JellyMax und Streamyfin

Die App (Streamyfin oder JellyMax) meldet ihren Push-Token beim Streamyfin-Plugin bzw. JellyMax Core an, mit der Jellyfin-Benutzer-ID.
Dieses Plugin liest die Tokens über die feste Schnittstelle `JellyMaxBridge` von JellyMax Core (beim offiziellen
Plugin per Reflection auf dessen Datenbank) und schickt die Nachricht wie das Streamyfin-Plugin selbst über Expos Push-Dienst. Die Daten (`id`, `seriesId`, `seasonIndex`, `type`) sind dieselben,
daher öffnet ein Tipp die Folge bzw. den Film.

> Schalte in JellyMax Core bzw. im Streamyfin-Plugin unter *Notifications* **Item Added** und **Awaited Title** aus, sonst kommen Nachrichten doppelt.

### JellyTV

Dieses Plugin ruft per Reflection JellyTVs eigene Sendefunktion
`JellyTVPushService.SendCustomAsync(Titel, Text, Benutzer-IDs)` auf. Gezählt werden die Geräte über
`JellyTVUserStore.GetTokensForUsers`.

* `SendCustomAsync` beachtet die Benachrichtigungs-Einstellungen der Nutzer in JellyTV **nicht**.
  Wer keine Nachrichten will, wird hier unter „Benutzer“ ausgeschlossen.
* Es gehen nur Titel und Text mit. Ein Tipp öffnet die JellyTV-App, aber nicht direkt die Folge.
* Schalte auch im JellyTV-Plugin **Item Added** aus.
* Ändert JellyTV diese Methoden, steht eine Warnung im Server-Log, und Streamyfin funktioniert weiter.

## Verlauf

Jede gesendete Nachricht landet in `plugins/configurations/PushNotifications/history.json`: Zeit,
Benutzer, Art (Neue Folge / Anfrage / Test), Titel, Text und an welche Geräte sie ging. Einträge,
die älter als die eingestellte Zahl an Tagen sind (Standard **30**), werden automatisch gelöscht.
Ansehen, nach Benutzer filtern und löschen geht im Tab **Verlauf**.

### Zahl am App-Icon (iOS)

Jede Nachricht an Streamyfin trägt die Zahl fürs App-Icon: wie viele Nachrichten der Nutzer bekommen hat,
seit er zuletzt die Mitteilungsliste in der App geöffnet hat, diese mitgezählt. Testnachrichten zählen
nicht, wie in der Liste. Öffnet er die Liste, meldet die App das an `POST /PushNotifications/Me/History/Seen`;
der Zeitpunkt steht pro Nutzer in `plugins/configurations/PushNotifications/seen.json`. Die App setzt die
Zahl beim Öffnen selbst neu, die Zahl in der Nachricht zählt nur, solange sie geschlossen ist.

## Doppelte Nachrichten

Das Plugin merkt sich in `plugins/configurations/PushNotifications/sent.json` (ein Jahr lang), worüber
es wen schon benachrichtigt hat: pro Folge (Serie + Staffel + Folgennummer), pro angefragter Staffel
und pro angefragtem Film. Ein erneuter Scan oder eine ersetzte Datei löst daher keine zweite Nachricht aus.

---

## Einstellungen

| Tab | Einstellung | Standard |
|---|---|---|
| Allgemein | Hauptschalter | an |
| Allgemein | An Streamyfin / an JellyTV senden | an / an |
| Allgemein | Wartezeit nach neuem Inhalt | 120 s |
| Allgemein | Ausgeschlossene Benutzer | keine |
| Neue Folgen | Ein/Aus | an |
| Neue Folgen | Wann gilt eine Serie als verfolgt | auf dem aktuellen Stand |
| Neue Folgen | Zuletzt geschaut vor höchstens (Tage) | 0 = egal |
| Neue Folgen | Neue Staffeln immer melden | an |
| Neue Folgen | Auch bei Specials | aus |
| Seerr-Anfragen | Ein/Aus, Adresse, API-Schlüssel | aus |
| Verlauf | Verlauf aufheben (Tage) | 30 |

**Texte, Platzhalter:**

| Text | Platzhalter | Standard |
|---|---|---|
| Neue Folge, Titel | `{series}` `{title}` `{code}` `{season}` `{episode}` `{count}` `{lastCode}` | `{series}` |
| Neue Folge, eine | | `Neue Folge verfügbar: {code} – {title}` |
| Neue Folge, mehrere | | `{count} neue Folgen verfügbar, ab {code}` |
| Anfrage Film, Titel / Text | `{title}` `{year}` | `{title}` / `Deine Anfrage ist jetzt verfügbar.` |
| Anfrage Serie, Titel / Text | `{series}` `{seasons}` `{count}` `{code}` `{title}` | `{series}` / `Deine Anfrage ist jetzt verfügbar: {seasons}` |

Im Tab **Testen**: Test-Benachrichtigung an einen Benutzer, und ein **Probelauf** für eine Folge oder
einen Film (ID oder ganze Adresse einfügen). Er zeigt pro Benutzer, ob und warum er benachrichtigt
würde, und was Seerr gesagt hat.

---

## Installieren

In Jellyfin unter Dashboard → Plugins → Repositories verwalten diese Adresse eintragen (eine für alle
Plugins aus [jellyfin-plugins](https://github.com/zerso0408/jellyfin-plugins)):

```
https://raw.githubusercontent.com/zerso0408/jellyfin-plugins/main/manifest.json
```

Danach steht **Push Notifications** im Katalog, und Jellyfin hält es über die geplante Aufgabe „Plugins aktualisieren“
aktuell. Neue Versionen werden nach einem Neustart des Servers aktiv.

## Bauen

```bash
python build/release.py --build-only
```

Benötigt das .NET 10 SDK. In `dist/` liegen danach ein Ordner zum Kopieren ins Plugin-Verzeichnis und
das ZIP.

## Neue Version veröffentlichen

`version` und `changelog` in `src/Jellyfin.Plugin.PushNotifications/meta.json` ändern und auf `main` pushen. GitHub Actions baut das Plugin, legt
das Release an und trägt es in `manifest.json` ein.

## Grenzen

* Folgen ohne Staffel- oder Folgennummer werden ignoriert.
* Ohne Streamyfin- oder JellyTV-Plugin oder ohne registriertes Gerät wird nichts gesendet.
* Seerr-Benutzer ohne verknüpften Jellyfin-Benutzer (und ohne gleichen Namen) bekommen keine Nachricht.
  Der Probelauf zeigt sie an.
* Streamyfin sendet über Expos Push-Dienst (`exp.host`), JellyTV über seinen Relay. Der Server braucht Internet.
