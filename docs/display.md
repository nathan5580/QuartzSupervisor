# Appearance and schedules

## Make the dashboard part of your app

The package includes the logo, typography, dot grid and light and dark palettes. The rightmost header button opens display settings. Switch the language, choose a theme, change table density or use full screen when available. Operators can still switch between light and dark directly from the header.

```csharp
using QuartzSupervisor.Dashboard;

builder.Services.AddQuartzSupervisor(o => o.Branding(b =>
{
    b.Title = "Operations";
    b.Logo = "/images/operations.svg";
    b.Favicon = "/images/icon.png";
    b.PrimaryColor = "#04786F";
    b.Language = "auto";
    b.Theme = "system";
    b.Compact = false;
    b.ShowGrid = true;
    b.ShowPoweredBy = false;
    b.Links.Add("Runbook", "/help/schedules");
}));
```

All properties are available in the `Branding` section when the dashboard is registered from configuration.

```json
{
  "Dashboard": {
    "Branding": {
      "Title": "Operations",
      "Language": "fr",
      "Theme": "light",
      "PrimaryColor": "#04786F",
      "Links": { "Runbook": "https://docs.example.org/operations" }
    }
  }
}
```

Serve the images through the application using paths starting with a slash. A host running under `/portal` resolves `/images/icon.png` to `/portal/images/icon.png`. External navigation links require HTTPS and open in a separate tab. Use six-digit hex colors. The dashboard derives readable foreground and button colors for both themes. The dot grid is optional.

The supported defaults are `en`, `fr`, `de`, `lb` and `auto`. The latter follows the browser's preferred supported language. English is the default. The dashboard does not change the application's culture. It leaves identifiers, operator text, expressions, values from Quartz and job diagnostics intact. Some detailed technical messages and configuration values remain in English.

The language choice uses a path-scoped preference cookie. A language change reloads the page after confirmation, so save edits first. Theme, density and job shortcuts use local browser storage. Settings are scoped to this mount and a hash of the available browser identity. Anonymous visitors in the same browser profile share preferences. Avoid shared anonymous workstations when job names are confidential.

## Read the first screen

The scheduler header shows its state and the last update in UTC. The next task opens its job, and the calendar link below opens the trigger. Select **Running** to see progress or **Failed in 24h** to investigate a failure. Select the failed count in the chart legend to restrict the list to its selected period. **Failed in 24h** always shows the last day of available history. The URL keeps the active filter and period when you return from a run. A plus sign marks a lower bound. A dash means that history is unavailable. Switch to duration to see whether p95 covers individual outcomes or is the highest p95 of the displayed intervals.

Practice in the [five-minute exercise](../Samples/Browser/README.md#five-minute-operator-exercise). The browser playground simulates a successful correction. The .NET example deliberately keeps its validation job in failure.

On a tablet the schedule sits beside activity. On a phone, expand **Up next** to see the rest of the schedule. Tap **Filters** in the multi-API view to choose services or isolate those that need attention. Short screens put the time and job side by side. Compact mode also reduces row spacing on larger screens.

## Build a schedule

1. Open a job, select **Add trigger** and supply a name. You can also start from **Triggers**, choose **Create trigger** and select **Browse jobs**. Search and choose an existing job to fill both the name and group without leaving your draft. Definition editing requires administration access.
2. Select a cron preset. Try **Monday to Friday**, **08:30**, **Europe/Luxembourg**. The resulting Quartz expression is `0 30 8 ? * MON-FRI`. The time zone is stored separately.
3. Choose an exclusion calendar for holidays. On phones, expand **Dates, priority, calendar and misfires** to edit these settings. A weekday preset only filters weekends.
4. Review the projected starts. The review uses Quartz, the selected calendar, the start and end bounds and the time zone. The inline pattern hint ignores exclusions. The review flags changes of UTC offset between the returned dates and repeated local times. Compare each local time with its UTC instant. The recovery note describes the selected misfire policy. The dates show normal scheduled starts.
5. Check simultaneous starts. Quartz Supervisor compares up to ten projected instants against up to 25 other active triggers of the same job. The comparison can be partial or unavailable. It checks exact coincidences, so also consider run duration, retries and available concurrency.
6. Check the highlighted changes beside the proposed dates. Use **Back to editing** to keep your draft, or save the reviewed schedule. The server checks authorization and the existing revision again. Reopen an externally changed trigger before applying a new edit.

Use **Advanced cron** for expressions such as `0 10 8 ? * MON#1`. The editor preserves the raw expression until you explicitly pick a preset or edit the text. A day-of-month preset can skip short months. A cron interval restarts at its containing time boundary. For example, an interval of seven minutes within the hour has a shorter gap between minute 56 and the next hour. Choose **Simple interval** for fixed elapsed time.

Some remote schedulers expose only read access or a subset of management features. Quartz 3 connector hosts keep advanced definition editing in the service. See the [Quartz cron reference](https://www.quartz-scheduler.net/documentation/quartz-4.x/tutorial/crontriggers.html) and [host access settings](configuration.md).
