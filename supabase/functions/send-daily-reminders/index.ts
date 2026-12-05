import { createClient } from "https://esm.sh/@supabase/supabase-js@2";
import webpush from "npm:web-push@3.6.7";

interface PushSubRow {
  id: string;
  user_id: string;
  endpoint: string;
  p256dh: string;
  auth: string;
  reminder_time: string;
  timezone: string;
  last_sent_date: string | null;
}

function getLocalDateAndMinutes(now: Date, timeZone: string): { dateStr: string; minutes: number } {
  const tz = timeZone || "UTC";
  try {
    const parts = new Intl.DateTimeFormat("en-CA", {
      timeZone: tz,
      year: "numeric",
      month: "2-digit",
      day: "2-digit",
      hour: "2-digit",
      minute: "2-digit",
      hour12: false,
    }).formatToParts(now);

    const get = (type: string) => parts.find((p) => p.type === type)?.value ?? "00";
    const hour = parseInt(get("hour"), 10) % 24;
    const minute = parseInt(get("minute"), 10);
    return {
      dateStr: `${get("year")}-${get("month")}-${get("day")}`,
      minutes: hour * 60 + minute,
    };
  } catch {
    const dateStr = now.toISOString().slice(0, 10);
    return { dateStr, minutes: now.getUTCHours() * 60 + now.getUTCMinutes() };
  }
}

function parseTimeToMinutes(hhmm: string): number {
  const m = /^(\d{1,2}):(\d{2})$/.exec((hhmm || "").trim());
  if (!m) return 19 * 60;
  return parseInt(m[1], 10) * 60 + parseInt(m[2], 10);
}

Deno.serve(async (req) => {
  const expectedSecret = Deno.env.get("CRON_SECRET");
  if (expectedSecret) {
    const provided = req.headers.get("x-cron-secret");
    if (provided !== expectedSecret) {
      return new Response(JSON.stringify({ error: "Unauthorized" }), {
        status: 401,
        headers: { "Content-Type": "application/json" },
      });
    }
  }

  const supabaseUrl = Deno.env.get("SUPABASE_URL")!;
  const serviceRoleKey = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY")!;
  const vapidPublicKey = Deno.env.get("VAPID_PUBLIC_KEY")!;
  const vapidPrivateKey = Deno.env.get("VAPID_PRIVATE_KEY")!;
  const vapidSubject = Deno.env.get("VAPID_SUBJECT") || "mailto:admin@calorietracker.app";

  if (!vapidPublicKey || !vapidPrivateKey) {
    return new Response(JSON.stringify({ error: "VAPID secrets not configured." }), {
      status: 500,
      headers: { "Content-Type": "application/json" },
    });
  }

  webpush.setVapidDetails(vapidSubject, vapidPublicKey, vapidPrivateKey);
  const supabase = createClient(supabaseUrl, serviceRoleKey);

  const { data: subs, error } = await supabase
    .from("push_subscriptions")
    .select("id, user_id, endpoint, p256dh, auth, reminder_time, timezone, last_sent_date")
    .eq("enabled", true);

  if (error) {
    return new Response(JSON.stringify({ error: error.message }), {
      status: 500,
      headers: { "Content-Type": "application/json" },
    });
  }

  const now = new Date();
  let sent = 0;
  let skippedLogged = 0;
  let expiredRemoved = 0;
  let errors = 0;

  for (const sub of (subs ?? []) as PushSubRow[]) {
    const { dateStr, minutes } = getLocalDateAndMinutes(now, sub.timezone);
    if (sub.last_sent_date === dateStr) continue;

    const targetMinutes = parseTimeToMinutes(sub.reminder_time);
    // Fire within a 60-minute window after the user's chosen time (max once per day via last_sent_date)
    if (minutes < targetMinutes || minutes >= targetMinutes + 60) continue;

    // Skip if user already logged at least one meal today
    const { count } = await supabase
      .from("food_log_entries")
      .select("id", { count: "exact", head: true })
      .eq("user_id", sub.user_id)
      .eq("date", dateStr)
      .eq("is_deleted", false);

    if ((count ?? 0) > 0) {
      await supabase
        .from("push_subscriptions")
        .update({ last_sent_date: dateStr })
        .eq("id", sub.id);
      skippedLogged++;
      continue;
    }

    try {
      await webpush.sendNotification(
        {
          endpoint: sub.endpoint,
          keys: {
            p256dh: sub.p256dh,
            auth: sub.auth,
          },
        },
        JSON.stringify({
          title: "Calorie Tracker",
          body: "Don't forget to log today's meals!",
        }),
      );

      await supabase
        .from("push_subscriptions")
        .update({ last_sent_date: dateStr })
        .eq("id", sub.id);
      sent++;
    } catch (err: unknown) {
      const statusCode = (err as { statusCode?: number })?.statusCode;
      if (statusCode === 404 || statusCode === 410) {
        await supabase.from("push_subscriptions").delete().eq("id", sub.id);
        expiredRemoved++;
      } else {
        console.error("Push send failed for sub", sub.id, err);
        errors++;
      }
    }
  }

  return new Response(
    JSON.stringify({ checked: subs?.length ?? 0, sent, skippedLogged, expiredRemoved, errors }),
    { status: 200, headers: { "Content-Type": "application/json" } },
  );
});
