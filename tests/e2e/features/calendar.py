"""Outlook calendar end to end: calendars, meetings across mailboxes (invitations as events + meeting-request mail,
responses, organizer updates, cancellation), recurring series and their occurrences, calendarView (+ delta),
free/busy (getSchedule, findMeetingTimes), event attachments, Teams online meetings, group calendars, permissions."""
import base64
import time
from datetime import datetime, timedelta, timezone

from harness import Api, SALES_TEAM, USERS

NAME = "calendar"
TITLE = "Calendar: meetings across mailboxes, recurrence, calendarView/delta, free/busy, online meetings, permissions"


def narrow_client(ctx, admin, user, scopes):
    """A delegated token carrying exactly `scopes` (fresh public client: Entra v2 tokens carry every consented scope)."""
    app = admin.post("/applications", {"displayName": f"e2e calendar {ctx.marker} {user} {' '.join(scopes)}", "isFallbackPublicClient": True,
                                       "publicClient": {"redirectUris": ["http://localhost"]}})
    token = ctx.token_request({"client_id": app.get("appId"), "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                               "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, token.get("access_token") or "")


def slot(day, hour, minute=0):
    return {"dateTime": f"{day}T{hour:02d}:{minute:02d}:00", "timeZone": "UTC"}


def by_subject(api, subject, path="/me/events"):
    quoted = subject.replace("'", "''")
    return api.get(f"{path}?$filter=subject eq '{quoted}'").value


def run(ctx):
    mk = ctx.marker
    megan_id, adele_id = USERS["megan"][0], USERS["adele"][0]
    scopes = ["Calendars.ReadWrite", "Mail.ReadWrite"]
    megan, adele, alex, lynne = (ctx.user(u, scopes) for u in ("megan", "adele", "alex", "lynne"))
    admin = ctx.user("megan", ["Application.ReadWrite.All"])
    today = datetime.now(timezone.utc).date()
    # A quiet week three weeks out (seeded meetings are tomorrow and the day after); `mon` is a Monday.
    mon = today + timedelta(days=21 + (7 - (today + timedelta(days=21)).weekday()) % 7)
    d = [str(mon + timedelta(days=i)) for i in range(14)]
    week = f"startDateTime={d[0]}T00:00:00Z&endDateTime={d[7]}T00:00:00Z"

    # ------------------------------------------------------------------ calendars
    default = ctx.expect(megan.get("/me/calendar"), 200, "GET /me/calendar: the default calendar", lambda r: r.get("isDefaultCalendar") is True)
    ctx.expect(megan.get("/me/calendars"), 200, "GET /me/calendars lists it", lambda r: any(c.get("id") == default.get("id") for c in r.value))
    side = ctx.expect(megan.post("/me/calendars", {"name": f"Launch plan {mk}"}), 201, "create a secondary calendar -> 201 (Location)",
                      lambda r: r.get("isDefaultCalendar") is False and r.get("canEdit") is True and r.headers.get("location"))
    ctx.expect(megan.patch(f"/me/calendars/{side.get('id')}", {"color": "lightGreen"}), 200, "PATCH calendar color", lambda r: r.get("color") == "lightGreen")
    side_event = ctx.expect(megan.post(f"/me/calendars/{side.get('id')}/events", {"subject": f"Launch prep {mk}", "start": slot(d[1], 7), "end": slot(d[1], 8)}), 201,
                            "create an event in the secondary calendar")
    ctx.expect(megan.get(f"/me/calendars/{side.get('id')}/events"), 200, "the secondary calendar lists it",
               lambda r: [e.get("id") for e in r.value] == [side_event.get("id")])
    ctx.expect(megan.get(f"/me/calendar/events?$top=100&$select=subject"), 200, "...and the default calendar does not",
               lambda r: all(e.get("id") != side_event.get("id") for e in r.value))
    ctx.expect(megan.post("/me/events", {"subject": "backwards", "start": slot(d[1], 10), "end": slot(d[1], 9)}), 400,
               "an event ending before it starts -> 400")

    # ------------------------------------------------------------------ a meeting across mailboxes
    subject = f"Retail launch review {mk}"
    meeting = ctx.expect(megan.post("/me/events", {
        "subject": subject, "body": {"contentType": "HTML", "content": "<p>Store list and budget.</p>"},
        "start": slot(d[2], 10), "end": slot(d[2], 11), "location": {"displayName": "Conf Room Rainier"}, "isOnlineMeeting": True,
        "attendees": [{"type": "required", "emailAddress": {"address": "adele@contoso.com", "name": "Adele Vance"}},
                      {"type": "optional", "emailAddress": {"address": "alex@contoso.com", "name": "Alex Wilber"}},
                      {"type": "required", "emailAddress": {"address": "pavel@fabrikam.com", "name": "Pavel Bansky"}}]}), 201,
        "organizer creates a meeting -> 201 (Location, organizer, Teams join URL)",
        lambda r: r.get("isOrganizer") is True and r.get("organizer", {}).get("emailAddress", {}).get("address") == "megan@contoso.com"
        and r.get("responseStatus", {}).get("response") == "organizer" and r.get("onlineMeeting", {}).get("joinUrl", "").startswith("https://teams.microsoft.com/")
        and r.headers.get("location", "").endswith(r.get("id", "?")) and r.get("body", {}).get("contentType") == "html")
    ctx.check("every attendee starts with status 'none'", [a.get("status", {}).get("response") for a in meeting.get("attendees", [])] == ["none"] * 3,
              meeting.get("attendees"))
    ctx.check("location is mirrored in locations[]", [x.get("displayName") for x in meeting.get("locations", [])] == ["Conf Room Rainier"], meeting.get("locations"))
    copy = (by_subject(adele, subject) or [{}])[0]
    ctx.check("Adele's calendar has the invitation: not organizer, notResponded, same iCalUId and join URL",
              copy.get("isOrganizer") is False and copy.get("responseStatus", {}).get("response") == "notResponded"
              and copy.get("iCalUId") == meeting.get("iCalUId") and copy.get("onlineMeeting", {}).get("joinUrl") == meeting.get("onlineMeeting", {}).get("joinUrl"), copy)
    request = adele.get(f"/me/mailFolders/inbox/messages?$filter=subject eq '{subject}'&$select=subject,meetingMessageType,from,isRead").value
    ctx.check("...and a meeting request in her Inbox (meetingMessageType meetingRequest, from Megan)",
              len(request) == 1 and request[0].get("meetingMessageType") == "meetingRequest"
              and request[0]["from"]["emailAddress"]["address"] == "megan@contoso.com", request)
    ctx.check("the meeting request is typed #microsoft.graph.eventMessageRequest in the message list",
              request and request[0].get("@odata.type") == "#microsoft.graph.eventMessageRequest", request[:1])
    ctx.check("the optional attendee (Alex) got the invitation too", len(by_subject(alex, subject)) == 1)
    ctx.expect(adele.post(f"/me/events/{copy.get('id')}/accept", {"comment": "I'll bring the store list.", "sendResponse": True}), 202, "Adele accepts -> 202")
    ctx.expect(adele.get(f"/me/events/{copy.get('id')}?$select=responseStatus,showAs"), 200, "her copy says accepted / busy",
               lambda r: r.get("responseStatus", {}).get("response") == "accepted" and r.get("showAs") == "busy")
    alex_copy = (by_subject(alex, subject) or [{}])[0]
    ctx.expect(alex.post(f"/me/events/{alex_copy.get('id')}/tentativelyAccept", {"comment": "maybe", "sendResponse": True}), 202, "Alex tentatively accepts -> 202")
    ctx.expect(alex.get(f"/me/events/{alex_copy.get('id')}?$select=showAs"), 200, "his copy shows tentative", lambda r: r.get("showAs") == "tentative")
    tracked = {a["emailAddress"]["address"]: a.get("status", {}).get("response") for a in megan.get(f"/me/events/{meeting.get('id')}?$select=attendees").get("attendees", [])}
    ctx.check("the organizer's copy tracks the answers (accepted / tentativelyAccepted / none)",
              tracked == {"adele@contoso.com": "accepted", "alex@contoso.com": "tentativelyAccepted", "pavel@fabrikam.com": "none"}, tracked)
    answers = megan.get(f"/me/mailFolders/inbox/messages?$filter=endswith(subject,'{subject}')&$select=subject,meetingMessageType,body").value
    kinds = {m.get("subject"): m.get("meetingMessageType") for m in answers}
    ctx.check("Megan's inbox has the response messages (Accepted:/Tentative:)",
              kinds.get(f"Accepted: {subject}") == "meetingAccepted" and kinds.get(f"Tentative: {subject}") == "meetingTenativelyAccepted", kinds)
    ctx.expect(megan.post(f"/me/events/{meeting.get('id')}/accept", {}), 400, "the organizer cannot respond to their own meeting -> 400")
    ctx.expect(adele.post(f"/me/events/{copy.get('id')}/cancel", {"comment": "no"}), (400, 403), "an attendee cannot cancel the meeting")
    ctx.expect(megan.patch(f"/me/events/{meeting.get('id')}", {"location": {"displayName": "Conf Room Baker"}, "subject": f"{subject} (moved)"}), 200,
               "organizer moves the room and renames", lambda r: r.get("location", {}).get("displayName") == "Conf Room Baker")
    ctx.expect(adele.get(f"/me/events/{copy.get('id')}?$select=subject,location"), 200, "the change reaches the attendee's copy",
               lambda r: r.get("location", {}).get("displayName") == "Conf Room Baker" and r.get("subject") == f"{subject} (moved)")

    # ------------------------------------------------------------------ calendarView, free/busy, findMeetingTimes
    view = megan.get(f"/me/calendarView?{week}&$select=subject,start,end")
    ctx.expect(view, 200, "calendarView over the week: the meeting, context .../calendarView",
               lambda r: any(e.get("id") == meeting.get("id") for e in r.value) and "/calendarView(" in r.get("@odata.context", ""))
    ctx.expect(megan.get("/me/calendarView"), 400, "calendarView without a window -> 400 ErrorInvalidParameter",
               lambda r: r.error.get("code") == "ErrorInvalidParameter")
    ctx.expect(megan.get(f"/me/calendarView?startDateTime={d[3]}T00:00:00Z&endDateTime={d[4]}T00:00:00Z&$select=subject"), 200,
               "a window on another day excludes it", lambda r: all(e.get("id") != meeting.get("id") for e in r.value))
    pacific = megan.get(f"/me/calendarView?startDateTime={d[2]}T00:00:00Z&endDateTime={d[3]}T00:00:00Z&$select=subject,start",
                        headers={"Prefer": 'outlook.timezone="Pacific Standard Time"'})
    hit = next((e for e in pacific.value if e.get("id") == meeting.get("id")), {})
    ctx.check("Prefer: outlook.timezone returns start in that time zone (10:00 UTC = 02:00 PST)",
              hit.get("start", {}).get("timeZone") == "Pacific Standard Time" and hit.get("start", {}).get("dateTime", "").startswith(f"{d[2]}T02:00"), hit)
    schedule = megan.post("/me/calendar/getSchedule", {"schedules": ["adele@contoso.com", "lynne@contoso.com", "nobody@contoso.com"],
                                                       "startTime": slot(d[2], 9), "endTime": slot(d[2], 12), "availabilityViewInterval": 30})
    rows = {s.get("scheduleId"): s for s in schedule.value}
    ctx.expect(schedule, 200, "getSchedule: Adele busy 10-11 (availabilityView 002200), Lynne free",
               lambda r: rows.get("adele@contoso.com", {}).get("availabilityView") == "002200"
               and rows.get("lynne@contoso.com", {}).get("availabilityView") == "000000"
               and any(i.get("status") == "busy" for i in rows.get("adele@contoso.com", {}).get("scheduleItems", [])))
    ctx.check("getSchedule reports an unknown mailbox per schedule (ErrorMailRecipientNotFound)",
              rows.get("nobody@contoso.com", {}).get("error", {}).get("responseCode") == "ErrorMailRecipientNotFound", rows.get("nobody@contoso.com"))
    suggestions = megan.post("/me/findMeetingTimes", {"attendees": [{"type": "required", "emailAddress": {"address": "adele@contoso.com"}}],
                                                      "timeConstraint": {"timeSlots": [{"start": slot(d[2], 9), "end": slot(d[2], 13)}]},
                                                      "meetingDuration": "PT1H", "maxCandidates": 5})
    starts = [s["meetingTimeSlot"]["start"]["dateTime"][11:16] for s in suggestions.get("meetingTimeSuggestions") or []]
    ctx.expect(suggestions, 200, "findMeetingTimes suggests the free hours around the meeting (not 10:00)",
               lambda r: starts and "10:00" not in starts and "09:00" in starts and "11:00" in starts)

    # ------------------------------------------------------------------ cancel and decline
    ctx.expect(megan.post(f"/me/events/{meeting.get('id')}/cancel", {"comment": f"Moved to next week ({mk})"}), 202, "organizer cancels -> 202")
    ctx.expect(megan.get(f"/me/events/{meeting.get('id')}"), 404, "the organizer's event is gone")
    ctx.expect(adele.get(f"/me/events/{copy.get('id')}?$select=isCancelled,subject"), 200, "Adele's copy is marked cancelled",
               lambda r: r.get("isCancelled") is True and r.get("subject", "").startswith("Canceled: "))
    cancelled = adele.get("/me/mailFolders/inbox/messages?$filter=startswith(subject,'Canceled: ')&$select=subject,meetingMessageType,body&$top=50").value
    ctx.check("...and a cancellation in her Inbox carrying the organizer's comment",
              any(m.get("meetingMessageType") == "meetingCancelled" and mk in m.get("body", {}).get("content", "") for m in cancelled), cancelled)
    ctx.expect(adele.get(f"/me/calendarView?startDateTime={d[2]}T00:00:00Z&endDateTime={d[3]}T00:00:00Z&$select=isCancelled"),
               200, "the cancelled copy is still visible in calendarView, flagged isCancelled",
               lambda r: any(e.get("id") == copy.get("id") and e.get("isCancelled") is True for e in r.value))

    # ------------------------------------------------------------------ Adele's mail agent leaves meeting messages alone
    # The meeting request and the cancellation above landed in Adele's Inbox. Her persona agent (packs/agents.yaml)
    # acknowledges plain mail with 'RE: <subject>' but must not answer meeting messages. A plain mail sent now is the
    # control: agents handle changes in order, so once its reply is in, a reply to the earlier meeting mail would be too.
    mailer = ctx.user("megan", ["Mail.Send", "Mail.ReadWrite"])
    plain = f"Venue shortlist {mk}"
    ctx.expect(mailer.post("/me/sendMail", {"message": {"subject": plain, "body": {"contentType": "text", "content": "Two venues left."},
                                                        "toRecipients": [{"emailAddress": {"address": "adele@contoso.com"}}]}}), 202,
               "Megan sends Adele a plain mail -> 202")
    replies = []
    for _ in range(40):
        replies = [m for m in megan.get("/me/mailFolders/inbox/messages?$filter=startswith(subject,'RE: ')&$select=subject,from&$top=100").value
                   if mk in m.get("subject", "")]
        if any(m.get("subject") == f"RE: {plain}" for m in replies):
            break
        time.sleep(0.2)
    ctx.check("Adele's mail agent answers the plain mail ('RE: <subject>' from Adele)",
              any(m.get("subject") == f"RE: {plain}" and m.get("from", {}).get("emailAddress", {}).get("address") == "adele@contoso.com"
                  for m in replies), [m.get("subject") for m in replies])
    ctx.check("...but sent no 'RE:' auto-reply to the meeting request or the cancellation",
              not any(subject in m.get("subject", "") for m in replies), [m.get("subject") for m in replies])
    sync = ctx.expect(megan.post("/me/events", {"subject": f"Mark 9 specs {mk}", "start": slot(d[3], 15), "end": slot(d[3], 16),
                                                "attendees": [{"type": "required", "emailAddress": {"address": "lynne@contoso.com"}}]}), 201,
                      "second meeting with Lynne")
    lcopy = (by_subject(lynne, f"Mark 9 specs {mk}") or [{}])[0]
    ctx.expect(lynne.post(f"/me/events/{lcopy.get('id')}/decline", {"comment": "Out that day", "sendResponse": True}), 202, "Lynne declines -> 202")
    ctx.expect(lynne.get(f"/me/events/{lcopy.get('id')}"), 404, "a declined meeting leaves the attendee's calendar")
    ctx.expect(megan.get(f"/me/events/{sync.get('id')}?$select=attendees"), 200, "organizer sees 'declined'",
               lambda r: r.get("attendees", [{}])[0].get("status", {}).get("response") == "declined")
    ctx.check("Megan got 'Declined: ...' (meetingDeclined)", any(m.get("meetingMessageType") == "meetingDeclined" for m in megan.get(
        f"/me/mailFolders/inbox/messages?$filter=subject eq 'Declined: Mark 9 specs {mk}'&$select=meetingMessageType").value))

    # ------------------------------------------------------------------ recurring series: master, occurrences, exceptions
    standup = ctx.expect(megan.post("/me/events", {
        "subject": f"Launch standup {mk}", "start": slot(d[0], 9), "end": slot(d[0], 9, 15),
        "attendees": [{"type": "required", "emailAddress": {"address": "adele@contoso.com"}}],
        "recurrence": {"pattern": {"type": "weekly", "interval": 1, "daysOfWeek": ["monday", "wednesday", "friday"]},
                       "range": {"type": "numbered", "startDate": d[0], "numberOfOccurrences": 6}}}), 201,
        "create a weekly Mon/Wed/Fri series of 6 -> 201 seriesMaster", lambda r: r.get("type") == "seriesMaster" and r.get("recurrence"))
    window = f"startDateTime={d[0]}T00:00:00Z&endDateTime={d[13]}T23:59:59Z"
    instances = megan.get(f"/me/events/{standup.get('id')}/instances?{window}&$select=start,type,seriesMasterId,subject")
    dates = [i.get("start", {}).get("dateTime", "")[:10] for i in instances.value]
    ctx.expect(instances, 200, "instances: 6 occurrences on Mon/Wed/Fri, typed occurrence, pointing at the master",
               lambda r: dates == [d[0], d[2], d[4], d[7], d[9], d[11]] and all(i.get("type") == "occurrence" and i.get("seriesMasterId") == standup.get("id") for i in r.value))
    ctx.expect(megan.get(f"/me/events?$filter=startswith(subject,'Launch standup {mk}')"), 200, "GET /me/events lists the series master only",
               lambda r: [e.get("type") for e in r.value] == ["seriesMaster"])
    ctx.expect(megan.get(f"/me/calendarView?{window}&$filter=startswith(subject,'Launch standup')&$select=type&$top=50"), 200,
               "calendarView expands the series into its occurrences (no master)", lambda r: len(r.value) == 6 and {e.get("type") for e in r.value} == {"occurrence"})
    first = instances.value[0] if instances.value else {}
    ctx.expect(megan.get(f"/me/events/{first.get('id')}?$select=seriesMasterId"), 200, "an occurrence is addressable by id",
               lambda r: r.get("seriesMasterId") == standup.get("id"))
    ctx.expect(megan.patch(f"/me/events/{instances.value[1]['id'] if len(instances.value) > 1 else 'x'}", {"start": slot(d[2], 11), "end": slot(d[2], 11, 15)}), 200,
               "moving one occurrence makes it an exception", lambda r: r.get("type") == "exception")
    ctx.expect(megan.delete(f"/me/events/{instances.value[2]['id'] if len(instances.value) > 2 else 'x'}"), 204, "delete one occurrence")
    ctx.expect(megan.get(f"/me/events/{standup.get('id')}/instances?{window}&$select=type"), 200, "instances now: 4 occurrences + 1 exception",
               lambda r: sorted(i.get("type") for i in r.value) == ["exception", "occurrence", "occurrence", "occurrence", "occurrence"])
    ctx.expect(megan.patch(f"/me/events/{standup.get('id')}", {"subject": f"Launch standup v2 {mk}"}), 200, "rename the series")
    ctx.expect(megan.get(f"/me/events/{standup.get('id')}/instances?{window}&$select=subject,type"), 200,
               "the rename reaches the occurrences (the exception keeps its own copy)",
               lambda r: all(i.get("subject") == f"Launch standup v2 {mk}" for i in r.value if i.get("type") == "occurrence"))
    series_copy = (adele.get(f"/me/events?$filter=startswith(subject,'Launch standup')&$select=type,subject").value or [{}])[0]
    ctx.check("Adele got the series as a seriesMaster invitation", series_copy.get("type") == "seriesMaster", series_copy)
    ctx.expect(adele.post(f"/me/events/{series_copy.get('id')}/accept", {"sendResponse": False}), 202, "Adele accepts the whole series (sendResponse=false)")
    ctx.expect(adele.get(f"/me/calendarView?{window}&$filter=startswith(subject,'Launch standup')&$select=responseStatus&$top=50"), 200,
               "every occurrence in her calendarView is accepted", lambda r: r.value and {e.get("responseStatus", {}).get("response") for e in r.value} == {"accepted"})
    ctx.check("sendResponse=false: no response mail to the organizer",
              not megan.get(f"/me/mailFolders/inbox/messages?$filter=startswith(subject,'Accepted: Launch standup')&$select=id").value)
    daily = ctx.expect(megan.post("/me/events", {"subject": f"Focus time {mk}", "start": slot(d[0], 7), "end": slot(d[0], 8), "showAs": "busy",
                                                 "recurrence": {"pattern": {"type": "daily", "interval": 2},
                                                                "range": {"type": "endDate", "startDate": d[0], "endDate": d[6]}}}), 201,
                       "every other day until an end date")
    ctx.expect(megan.get(f"/me/events/{daily.get('id')}/instances?{window}&$select=start"), 200, "daily/2 with endDate: 4 occurrences",
               lambda r: [i["start"]["dateTime"][:10] for i in r.value] == [d[0], d[2], d[4], d[6]])
    monthly = ctx.expect(megan.post("/me/events", {"subject": f"Budget close {mk}", "start": slot(d[0], 16), "end": slot(d[0], 17),
                                                   "recurrence": {"pattern": {"type": "relativeMonthly", "interval": 1, "daysOfWeek": ["monday"], "index": "first"},
                                                                  "range": {"type": "numbered", "startDate": d[0], "numberOfOccurrences": 3}}}), 201,
                         "first Monday of each month, 3 times")
    months = megan.get(f"/me/events/{monthly.get('id')}/instances?startDateTime={d[0]}T00:00:00Z&endDateTime={mon + timedelta(days=150)}T00:00:00Z&$select=start").value
    ctx.check("relativeMonthly occurrences are first Mondays", len(months) == 3 and all(
        datetime.fromisoformat(i["start"]["dateTime"][:10]).weekday() == 0 and int(i["start"]["dateTime"][8:10]) <= 7 for i in months),
        [i["start"]["dateTime"][:10] for i in months])
    ctx.expect(megan.delete(f"/me/events/{daily.get('id')}"), 204, "delete a series")
    ctx.expect(megan.get(f"/me/calendarView?{window}&$filter=startswith(subject,'Focus time')&$select=id"), 200, "its occurrences are gone",
               lambda r: not r.value)

    # ------------------------------------------------------------------ calendarView delta (sync a window)
    delta_window = f"startDateTime={d[8]}T00:00:00Z&endDateTime={d[10]}T00:00:00Z"
    items, link = megan.delta(f"/me/calendarView/delta?{delta_window}")
    ctx.check("calendarView/delta initial round: the window's events and a deltaLink", items is not None and link
              and any(i.get("subject", "").startswith("Launch standup") for i in items), [i.get("subject") for i in items or []])
    added = megan.post("/me/events", {"subject": f"Store walk {mk}", "start": slot(d[8], 13), "end": slot(d[8], 14)})
    outside = megan.post("/me/events", {"subject": f"Far away {mk}", "start": slot(d[12], 13), "end": slot(d[12], 14)})
    round2 = megan.get(link)
    ctx.expect(round2, 200, "delta round 2: the new event in the window, not the one outside",
               lambda r: [i.get("id") for i in r.value] == [added.get("id")] and r.get("@odata.deltaLink"))
    megan.patch(f"/me/events/{added.get('id')}", {"start": slot(d[12], 9), "end": slot(d[12], 10)})
    round3 = megan.get(round2.get("@odata.deltaLink"))
    ctx.expect(round3, 200, "moving it out of the window reports @removed", lambda r: [(i.get("id"), i.get("@removed", {}).get("reason")) for i in r.value]
               == [(added.get("id"), "deleted")])
    ctx.check("the event outside the window never appeared", outside.get("id") not in {i.get("id") for i in round2.value + round3.value})

    # ------------------------------------------------------------------ event attachments
    agenda = b"1. Store list\n2. Budget\n"
    att = ctx.expect(megan.post(f"/me/events/{sync.get('id')}/attachments", {"@odata.type": "#microsoft.graph.fileAttachment", "name": "agenda.txt",
                                                                            "contentType": "text/plain", "contentBytes": base64.b64encode(agenda).decode()}), 201,
                     "attach a file to an event -> 201")
    ctx.expect(megan.get(f"/me/events/{sync.get('id')}/attachments"), 200, "list event attachments", lambda r: [a.get("name") for a in r.value] == ["agenda.txt"])
    raw = megan.get(f"/me/events/{sync.get('id')}/attachments/{att.get('id')}/$value")
    ctx.check("event attachment /$value returns the raw file", raw.status == 200 and raw.body == agenda, raw)
    ctx.expect(megan.get(f"/me/events/{sync.get('id')}?$select=hasAttachments"), 200, "event hasAttachments", lambda r: r.get("hasAttachments") is True)

    # ------------------------------------------------------------------ Teams online meetings
    teams = ctx.user("megan", ["OnlineMeetings.ReadWrite", "OnlineMeetingTranscript.Read.All"])
    body = {"externalId": f"launch-{mk}", "subject": f"Launch sync {mk}", "startDateTime": f"{d[5]}T15:00:00Z", "endDateTime": f"{d[5]}T16:00:00Z"}
    made = ctx.expect(teams.post("/me/onlineMeetings/createOrGet", body), 201, "onlineMeetings createOrGet (new externalId) -> 201 with a join URL",
                      lambda r: r.get("joinWebUrl", "").startswith("https://teams.microsoft.com/") and r.get("chatInfo", {}).get("threadId"))
    ctx.expect(teams.post("/me/onlineMeetings/createOrGet", body), 200, "createOrGet again -> 200, the same meeting",
               lambda r: r.get("id") == made.get("id") and r.get("joinWebUrl") == made.get("joinWebUrl"))
    ctx.expect(teams.get(f"/me/onlineMeetings/{made.get('id')}"), 200, "GET the online meeting", lambda r: r.get("subject") == f"Launch sync {mk}")
    retro = teams.get("/me/onlineMeetings/MSo2ZTdiNzY4ZS1tZWV0aW5n/transcripts")
    ctx.expect(retro, 200, "transcripts of the Q3 retrospective", lambda r: len(r.value) >= 1)
    content = teams.get(f"/me/onlineMeetings/MSo2ZTdiNzY4ZS1tZWV0aW5n/transcripts/{(retro.value or [{}])[0].get('id')}/content")
    ctx.check("transcript content has the action item", content.status == 200 and "Adele will prepare the Q4 store list" in content.text, content)
    ctx.expect(megan.get("/me/onlineMeetings/MSo2ZTdiNzY4ZS1tZWV0aW5n"), 403, "a calendar-only token cannot read online meetings -> 403")

    # ------------------------------------------------------------------ group calendar (Microsoft 365 group of the Sales team)
    group_api = ctx.user("megan", ["Group.ReadWrite.All"])
    offsite = ctx.expect(group_api.post(f"/groups/{SALES_TEAM}/events", {"subject": f"Team offsite {mk}", "start": slot(d[4], 13), "end": slot(d[4], 17)}), 201,
                         "create a group event (Group.ReadWrite.All) -> 201, organized by the group",
                         lambda r: r.get("organizer", {}).get("emailAddress", {}).get("name") == "Sales and Marketing")
    ctx.expect(group_api.get(f"/groups/{SALES_TEAM}/calendarView?startDateTime={d[4]}T00:00:00Z&endDateTime={d[5]}T00:00:00Z"), 200,
               "group calendarView lists it", lambda r: any(e.get("id") == offsite.get("id") for e in r.value))
    ctx.expect(group_api.get(f"/groups/{SALES_TEAM}/calendar/events/{offsite.get('id')}"), 200, "and the group calendar addresses it by id")
    cal_only = narrow_client(ctx, admin, "megan", ["Calendars.ReadWrite"])
    ctx.expect(cal_only.get(f"/groups/{SALES_TEAM}/events"), 403, "group events need a Group permission (Calendars.ReadWrite alone -> 403)")

    # ------------------------------------------------------------------ permissions
    reader = narrow_client(ctx, admin, "megan", ["Calendars.Read"])
    ctx.check("fresh client: token carries exactly Calendars.Read", reader.claims.get("scp") == "Calendars.Read", reader.claims.get("scp"))
    ctx.expect(reader.get(f"/me/calendarView?{week}&$select=subject"), 200, "Calendars.Read reads calendarView")
    ctx.expect(reader.post("/me/events", {"subject": "x", "start": slot(d[5], 8), "end": slot(d[5], 9)}), 403,
               "Calendars.Read cannot create events -> 403 ErrorAccessDenied", lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.get(f"/users/{adele_id}/events?$top=1"), 403, "another user's calendar without Calendars.Read.Shared -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(megan.get(f"/users/{adele_id}/calendar/events?$top=1"), 403, "Calendars.ReadWrite (no .Shared) cannot open Adele's calendar")
    app = ctx.app()
    ctx.expect(app.get(f"/users/{adele_id}/calendarView?{week}&$select=subject"), 200, "app-only (Calendars.Read role) reads Adele's calendarView",
               lambda r: any(e.get("subject", "").startswith("Launch standup") for e in r.value))
    ctx.expect(app.post(f"/users/{adele_id}/events", {"subject": "x", "start": slot(d[5], 8), "end": slot(d[5], 9)}), 403,
               "app-only without Calendars.ReadWrite cannot create events -> 403 ErrorAccessDenied", lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(megan.delete(f"/me/calendars/{side.get('id')}"), 204, "delete the secondary calendar -> 204")
    ctx.expect(megan.get(f"/me/events/{side_event.get('id')}"), 404, "its events went with it")
    ctx.expect(megan.get(f"/users/{megan_id}/calendars/{default.get('id')}"), 200, "the default calendar is still there")
