# Profile study goals

The profile redesign needs the additive `20261210133635_ProfileStudyGoals` migration and the new backend before publishing the frontend.

1. Apply `ProfileStudyGoals.sql` to the Cent database using the existing database deployment process. It adds one nullable `StudyGoalJson` column to `cent_users` and records the migration. Existing users retain the default goal until they save.
2. Deploy the backend with `deploy/Deploy-Backend.ps1`.
3. Build and publish the frontend using its hosting instructions.

Authenticated endpoints:

```http
GET /api/cent/v1/me/study-goal
PUT /api/cent/v1/me/study-goal
```

Example PUT body and response:

```json
{"dailyPages":15,"studyDays":[0,1,2,3,4,5],"examDate":"2027-04-15"}
```

Weekdays are Saturday (0) through Friday (6). Daily pages must be 1–60; select at least one distinct weekday. The exam date is optional and uses the Tehran calendar day, from today through 730 days ahead. The server takes account ownership from the authenticated session. Clearing the countdown saves a null exam date.

The profile calculates weekly pages and its pace suggestion from the saved schedule and accessible library's unread pages. It does not claim to measure daily study activity or modify dashboard progress.

The redesigned dashboard reads the same saved goal and adds `GET /api/cent/v1/me/study-activity` (authenticated). This returns `streakDays` and `studiedToday` from the account's existing `READER_DOCUMENT_OPEN` audit events and saved reading progress. Calendar days use Asia/Tehran; multiple opens on a day count once. A streak ending yesterday remains active until today ends. A missed day resets the current streak. Future timestamps and other users' activity are excluded. This endpoint requires no additional migration or historical data writes. `StudyActivityTests` and the authenticated HTTP tests cover these rules; `tests/browser/check-dashboard-redesign.mjs` covers dashboard layouts, values, links, fresh accounts and retry behavior with isolated API fixtures.

Verification: `ProfileStudyGoalTests` exercises authenticated HTTP reads/writes, defaults, persistence across clients, account isolation, invalid inputs, date clearing, and unchanged names. `tests/browser/check-profile-redesign.mjs` in the frontend exercises the responsive profile and goal controls with isolated API fixtures.

These changes and the migration have not been deployed or applied to the live database.
