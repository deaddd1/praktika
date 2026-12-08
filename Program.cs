using System.Globalization;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// Дозволяє віддавати статичні файли (логотип) з папки wwwroot
app.UseStaticFiles();

const string DataFilePath = "factory_data.json";
const string LogsDir = "Logs";
object fileLock = new();

Directory.CreateDirectory(LogsDir);
Directory.CreateDirectory("wwwroot");

AttendanceStore store = LoadStore(DataFilePath, fileLock);
WriteLog(LogsDir, "Сервер системи обліку відміток запущено.", fileLock);

app.MapGet("/", () => Results.Content(HtmlPage, "text/html; charset=utf-8"));

app.MapGet("/api/employees", () =>
{
    lock (fileLock)
    {
        return Results.Ok(store.Employees.OrderByDescending(e => e.Id));
    }
});

app.MapPost("/api/employees", (EmployeeRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.FullName) || string.IsNullOrWhiteSpace(req.Department) || string.IsNullOrWhiteSpace(req.CardUid))
        return Results.BadRequest(new { message = "Заповніть усі поля." });

    string name = req.FullName.Trim();
    string dept = req.Department.Trim();
    string uid = req.CardUid.Trim().ToUpperInvariant();

    lock (fileLock)
    {
        if (store.Employees.Any(e => e.CardUid.Equals(uid, StringComparison.OrdinalIgnoreCase)))
        {
            WriteLog(LogsDir, $"Спроба додати дублікат картки UID={uid} для '{name}'.", fileLock);
            return Results.BadRequest(new { message = $"Картка з UID {uid} вже зареєстрована." });
        }

        int nextId = store.Employees.Count == 0 ? 1 : store.Employees.Max(e => e.Id) + 1;
        store.Employees.Add(new Employee(nextId, name, dept, uid, true));
        SaveStore(DataFilePath, store, fileLock);
        WriteLog(LogsDir, $"Додано працівника #{nextId}: {name} ({dept}), UID={uid}.", fileLock);
    }

    return Results.Ok(new { message = $"Працівника {name} додано." });
});

// Новий ендпоїнт: видалення працівника за ID
app.MapDelete("/api/employees/{id:int}", (int id) =>
{
    lock (fileLock)
    {
        var emp = store.Employees.FirstOrDefault(e => e.Id == id);
        if (emp is null)
            return Results.NotFound(new { message = "Працівника не знайдено." });

        store.Employees.Remove(emp);
        SaveStore(DataFilePath, store, fileLock);
        WriteLog(LogsDir, $"Видалено працівника #{emp.Id}: {emp.FullName} ({emp.Department}), UID={emp.CardUid}.", fileLock);

        return Results.Ok(new { message = $"Працівника {emp.FullName} видалено." });
    }
});

app.MapPost("/api/scan", (ScanRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.CardUid))
        return Results.BadRequest(new { message = "Вкажіть UID картки." });

    string cardUid = req.CardUid.Trim().ToUpperInvariant();
    string eventType = (req.EventType ?? "IN").Trim().ToUpperInvariant();

    if (eventType != "IN" && eventType != "OUT")
        return Results.BadRequest(new { message = "Невірний тип події (дозволено IN або OUT)." });

    string nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    lock (fileLock)
    {
        var emp = store.Employees.FirstOrDefault(e => e.CardUid.Equals(cardUid, StringComparison.OrdinalIgnoreCase));

        if (emp is not null && !emp.IsActive)
        {
            WriteLog(LogsDir, $"Відхилено сканування заблокованої картки UID={cardUid} ({emp.FullName}, {eventType}).", fileLock);
            return Results.BadRequest(new { message = $"Картку {cardUid} ({emp.FullName}) заблоковано." });
        }

        int nextLogId = store.Logs.Count == 0 ? 1 : store.Logs.Max(l => l.Id) + 1;
        string fullName = emp?.FullName ?? "Невідомий працівник";
        string department = emp?.Department ?? "-";
        bool isKnown = emp is not null;

        store.Logs.Add(new AttendanceLog(
            nextLogId,
            emp?.Id,
            fullName,
            department,
            cardUid,
            eventType,
            nowStr,
            isKnown
        ));

        SaveStore(DataFilePath, store, fileLock);

        string msg = isKnown
            ? $"{fullName} ({department}) — зафіксовано {eventType}"
            : $"Невідома картка {cardUid} ({eventType}) — записано в журнал";

        WriteLog(LogsDir, $"[{eventType}] {msg} [UID={cardUid}, LogId={nextLogId}]", fileLock);

        return Results.Ok(new { known = isKnown, message = msg });
    }
});

app.MapGet("/api/logs", () =>
{
    lock (fileLock)
    {
        return Results.Ok(store.Logs.OrderByDescending(l => l.Id).Take(50));
    }
});

app.MapGet("/api/worktime", () =>
{
    lock (fileLock)
    {
        var summary = CalculateWorkTime(store);
        return Results.Ok(summary);
    }
});

app.Run();

static List<WorkTimeSummary> CalculateWorkTime(AttendanceStore store)
{
    var result = new List<WorkTimeSummary>();
    DateTime now = DateTime.Now;

    foreach (var emp in store.Employees)
    {
        var empLogs = store.Logs
            .Where(l => l.IsKnown && l.CardUid.Equals(emp.CardUid, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.Id)
            .ToList();

        TimeSpan totalWorked = TimeSpan.Zero;
        DateTime? lastInTime = null;
        int completedShifts = 0;

        foreach (var log in empLogs)
        {
            if (!DateTime.TryParseExact(log.ScannedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime scanTime))
                continue;

            if (log.EventType == "IN")
            {
                if (lastInTime is null)
                    lastInTime = scanTime;
            }
            else if (log.EventType == "OUT" && lastInTime is not null)
            {
                if (scanTime >= lastInTime.Value)
                {
                    totalWorked += (scanTime - lastInTime.Value);
                    completedShifts++;
                }
                lastInTime = null;
            }
        }

        bool isOnSite = lastInTime is not null;
        if (isOnSite && now >= lastInTime!.Value)
        {
            totalWorked += (now - lastInTime.Value);
        }

        int totalHours = (int)totalWorked.TotalHours;
        string formattedTime = $"{totalHours} год {totalWorked.Minutes} хв {totalWorked.Seconds} с";
        string status = isOnSite ? "На зміні (активна сесія)" : "Поза підприємством";

        result.Add(new WorkTimeSummary(
            emp.Id,
            emp.FullName,
            emp.Department,
            emp.CardUid,
            completedShifts,
            formattedTime,
            status,
            isOnSite
        ));
    }

    return result;
}

static AttendanceStore LoadStore(string path, object syncLock)
{
    lock (syncLock)
    {
        if (File.Exists(path))
        {
            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AttendanceStore>(json);
            if (loaded is not null)
                return loaded;
        }

        var initial = new AttendanceStore
        {
            Employees =
            [
                new Employee(1, "Іван Коваленко", "Цех №1", "04A1B2C3", true),
                new Employee(2, "Олена Мельник", "Відділ логістики", "04D4E5F6", true),
                new Employee(3, "Петро Бондар", "Цех №2", "04112233", true)
            ],
            Logs = []
        };

        SaveStore(path, initial, syncLock);
        return initial;
    }
}

static void SaveStore(string path, AttendanceStore data, object syncLock)
{
    var options = new JsonSerializerOptions { WriteIndented = true };
    string json = JsonSerializer.Serialize(data, options);
    File.WriteAllText(path, json);
}

static void WriteLog(string logsDir, string message, object syncLock)
{
    lock (syncLock)
    {
        Directory.CreateDirectory(logsDir);
        string logFile = Path.Combine(logsDir, $"attendance_{DateTime.Now:yyyy-MM-dd}.log");
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
        File.AppendAllText(logFile, line);
    }
}

record ScanRequest(string CardUid, string EventType);
record EmployeeRequest(string FullName, string Department, string CardUid);

record Employee(int Id, string FullName, string Department, string CardUid, bool IsActive);

record AttendanceLog(
    int Id,
    int? EmployeeId,
    string FullName,
    string Department,
    string CardUid,
    string EventType,
    string ScannedAt,
    bool IsKnown
);

record WorkTimeSummary(
    int Id,
    string FullName,
    string Department,
    string CardUid,
    int CompletedShifts,
    string TotalDuration,
    string CurrentStatus,
    bool IsOnSite
);

class AttendanceStore
{
    public List<Employee> Employees { get; set; } = [];
    public List<AttendanceLog> Logs { get; set; } = [];
}

partial class Program
{
    const string HtmlPage = """
    <!DOCTYPE html>
    <html lang="uk">
    <head>
        <meta charset="UTF-8">
        <meta name="viewport" content="width=device-width, initial-scale=1.0">
        <title>Система обліку відміток на заводі (RFID)</title>
        <style>
            body { font-family: Segoe UI, Tahoma, sans-serif; background: #f3f5f8; color: #1f2937; margin: 0; padding: 24px; }
            .container { max-width: 1100px; margin: 0 auto; }
            .header-bar { display: flex; align-items: center; justify-content: space-between; background: #fff; padding: 16px 24px; border-radius: 10px; box-shadow: 0 2px 8px rgba(0,0,0,0.06); margin-bottom: 20px; gap: 16px; }
            .brand { display: flex; align-items: center; gap: 16px; }
            .logo-img { width: 64px; height: 64px; object-fit: contain; border-radius: 8px; border: 1px solid #e5e7eb; padding: 4px; background: #fff; }
            .logo-fallback { width: 64px; height: 64px; border-radius: 8px; background: #2563eb; color: #fff; display: none; align-items: center; justify-content: center; font-weight: 700; font-size: 18px; }
            h1 { margin: 0; font-size: 22px; color: #111827; }
            .author-badge { text-align: right; font-size: 13px; color: #4b5563; background: #f9fafb; padding: 8px 12px; border-radius: 8px; border: 1px solid #e5e7eb; }
            .author-badge strong { display: block; color: #111827; font-size: 14px; }
            .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 20px; margin-bottom: 20px; }
            .card { background: #fff; border-radius: 10px; padding: 20px; box-shadow: 0 2px 8px rgba(0,0,0,0.06); margin-bottom: 20px; }
            h2 { margin-top: 0; font-size: 18px; border-bottom: 1px solid #e5e7eb; padding-bottom: 8px; display: flex; justify-content: space-between; align-items: center; }
            label { display: block; font-size: 13px; font-weight: 600; margin: 10px 0 4px; }
            input { width: 100%; padding: 8px 10px; border: 1px solid #d1d5db; border-radius: 6px; box-sizing: border-box; font-size: 14px; }
            .btn-row { display: flex; gap: 10px; margin-top: 14px; }
            button { cursor: pointer; border: none; border-radius: 6px; padding: 10px 14px; font-weight: 600; font-size: 14px; }
            .btn-in { background: #16a34a; color: #fff; flex: 1; }
            .btn-out { background: #dc2626; color: #fff; flex: 1; }
            .btn-primary { background: #2563eb; color: #fff; width: 100%; margin-top: 14px; }
            .btn-refresh { background: #e5e7eb; color: #1f2937; padding: 6px 12px; font-size: 12px; }
            .btn-del { background: #fee2e2; color: #991b1b; padding: 5px 10px; font-size: 12px; border-radius: 5px; }
            .btn-del:hover { background: #fecaca; }
            .quick-tags { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 8px; }
            .tag { background: #e5e7eb; padding: 4px 8px; border-radius: 4px; font-size: 12px; cursor: pointer; }
            .tag:hover { background: #d1d5db; }
            .status { margin-top: 12px; padding: 10px; border-radius: 6px; font-size: 14px; display: none; }
            .status.ok { display: block; background: #dcfce7; color: #166534; }
            .status.warn { display: block; background: #fef3c7; color: #92400e; }
            .status.err { display: block; background: #fee2e2; color: #991b1b; }
            table { width: 100%; border-collapse: collapse; margin-top: 10px; font-size: 14px; }
            th, td { text-align: left; padding: 10px; border-bottom: 1px solid #e5e7eb; }
            th { background: #f9fafb; font-weight: 600; }
            .badge-in { background: #dcfce7; color: #166534; padding: 3px 8px; border-radius: 12px; font-weight: 600; font-size: 12px; }
            .badge-out { background: #fee2e2; color: #991b1b; padding: 3px 8px; border-radius: 12px; font-weight: 600; font-size: 12px; }
            .badge-active { background: #dbeafe; color: #1e40af; padding: 3px 8px; border-radius: 12px; font-weight: 600; font-size: 12px; }
            .badge-off { background: #f3f4f6; color: #4b5563; padding: 3px 8px; border-radius: 12px; font-weight: 600; font-size: 12px; }
            .unknown-row { background: #fffbeb; }
            @media (max-width: 768px) { .grid { grid-template-columns: 1fr; } .header-bar { flex-direction: column; align-items: flex-start; } .author-badge { text-align: left; } }
        </style>
    </head>
    <body>
    <div class="container">
        <div class="header-bar">
            <div class="brand">
                <img src="/logo.jpg" alt="Логотип проєкту" class="logo-img" onerror="this.style.display='none'; document.getElementById('logoFallback').style.display='flex';">
                <div id="logoFallback" class="logo-fallback">RFID</div>
                <div>
                    <h1>Система обліку робочого часу за RFID-картками</h1>
                    <div style="font-size: 13px; color: #6b7280; margin-top: 2px;">Програмний прототип автоматизації прохідної підприємства</div>
                </div>
            </div>
            <div class="author-badge">
                <strong>Авторський проєкт</strong>
                Розробив: Крупка Іван Олександрович (гр. ІПЗ 4/2)<br>
                ТОВ «Есколайн» • 2026
            </div>
        </div>

        <div class="grid">
            <div class="card" style="margin-bottom: 0;">
                <h2>1. Емулятор зчитувача карт (Прохідна)</h2>
                <label for="scanUid">UID картки (або оберіть тестову нижче)</label>
                <input type="text" id="scanUid" placeholder="Наприклад: 04A1B2C3" value="04A1B2C3">
                <div class="quick-tags" id="quickTags"></div>
                <div class="btn-row">
                    <button class="btn-in" onclick="sendScan('IN')">Прикласти на ВХІД (IN)</button>
                    <button class="btn-out" onclick="sendScan('OUT')">Прикласти на ВИХІД (OUT)</button>
                </div>
                <div id="scanStatus" class="status"></div>
            </div>

            <div class="card" style="margin-bottom: 0;">
                <h2>2. Реєстрація нової картки працівника</h2>
                <label for="empName">ПІБ працівника</label>
                <input type="text" id="empName" placeholder="Наприклад: Андрій Шевченко">
                <label for="empDept">Підрозділ / Цех</label>
                <input type="text" id="empDept" placeholder="Наприклад: Цех №3">
                <label for="empUid">UID нової RFID-картки</label>
                <input type="text" id="empUid" placeholder="Наприклад: 04AABBCC">
                <button class="btn-primary" onclick="addEmployee()">Прив'язати картку до бази</button>
                <div id="empStatus" class="status"></div>
            </div>
        </div>

        <div class="card">
            <h2>
                <span>3. Автоматичний облік відпрацьованого часу</span>
                <button class="btn-refresh" onclick="loadWorkTime()">Оновити розрахунок</button>
            </h2>
            <table>
                <thead>
                    <tr>
                        <th>Працівник</th>
                        <th>Підрозділ</th>
                        <th>UID картки</th>
                        <th>Завершених змін</th>
                        <th>Відпрацьовано часу</th>
                        <th>Поточний статус</th>
                        <th>Дія</th>
                    </tr>
                </thead>
                <tbody id="workTimeBody"></tbody>
            </table>
        </div>

        <div class="card">
            <h2>4. Журнал подій прохідної</h2>
            <table>
                <thead>
                    <tr>
                        <th>ID</th>
                        <th>Час сканування</th>
                        <th>Працівник</th>
                        <th>Підрозділ</th>
                        <th>UID картки</th>
                        <th>Подія</th>
                    </tr>
                </thead>
                <tbody id="logsBody"></tbody>
            </table>
        </div>
    </div>

    <script>
        async function loadEmployees() {
            const res = await fetch('/api/employees');
            const data = await res.json();
            const box = document.getElementById('quickTags');
            box.innerHTML = '';
            data.forEach(emp => {
                const span = document.createElement('span');
                span.className = 'tag';
                span.textContent = `${emp.cardUid} (${emp.fullName})`;
                span.onclick = () => document.getElementById('scanUid').value = emp.cardUid;
                box.appendChild(span);
            });
            const unk = document.createElement('span');
            unk.className = 'tag';
            unk.textContent = '99999999 (Невідома)';
            unk.onclick = () => document.getElementById('scanUid').value = '99999999';
            box.appendChild(unk);
        }

        async function loadWorkTime() {
            const res = await fetch('/api/worktime');
            const items = await res.json();
            const tbody = document.getElementById('workTimeBody');
            tbody.innerHTML = '';
            items.forEach(item => {
                const tr = document.createElement('tr');
                const statusBadge = item.isOnSite
                    ? `<span class="badge-active">${item.currentStatus}</span>`
                    : `<span class="badge-off">${item.currentStatus}</span>`;
                tr.innerHTML = `
                    <td><strong>${item.fullName}</strong></td>
                    <td>${item.department}</td>
                    <td><code>${item.cardUid}</code></td>
                    <td>${item.completedShifts}</td>
                    <td><strong>${item.totalDuration}</strong></td>
                    <td>${statusBadge}</td>
                    <td><button class="btn-del" onclick="deleteEmployee(${item.id}, '${item.fullName.replace(/'/g, "\\'")}')">Видалити</button></td>
                `;
                tbody.appendChild(tr);
            });
        }

        async function deleteEmployee(id, name) {
            if (!confirm(`Видалити працівника "${name}" із системи?`)) return;
            const res = await fetch(`/api/employees/${id}`, { method: 'DELETE' });
            if (res.ok) {
                loadEmployees();
                loadWorkTime();
            }
        }

        async function loadLogs() {
            const res = await fetch('/api/logs');
            const logs = await res.json();
            const tbody = document.getElementById('logsBody');
            tbody.innerHTML = '';
            logs.forEach(row => {
                const tr = document.createElement('tr');
                if (!row.isKnown) tr.className = 'unknown-row';
                const badgeClass = row.eventType === 'IN' ? 'badge-in' : 'badge-out';
                tr.innerHTML = `
                    <td>#${row.id}</td>
                    <td>${row.scannedAt}</td>
                    <td><strong>${row.fullName}</strong></td>
                    <td>${row.department}</td>
                    <td><code>${row.cardUid}</code></td>
                    <td><span class="${badgeClass}">${row.eventType}</span></td>
                `;
                tbody.appendChild(tr);
            });
        }

        async function sendScan(eventType) {
            const cardUid = document.getElementById('scanUid').value;
            const status = document.getElementById('scanStatus');
            const res = await fetch('/api/scan', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ cardUid, eventType })
            });
            const data = await res.json();
            if (!res.ok) {
                status.className = 'status err';
                status.textContent = data.message;
            } else {
                status.className = data.known ? 'status ok' : 'status warn';
                status.textContent = data.message;
                loadLogs();
                loadWorkTime();
            }
        }

        async function addEmployee() {
            const fullName = document.getElementById('empName').value;
            const department = document.getElementById('empDept').value;
            const cardUid = document.getElementById('empUid').value;
            const status = document.getElementById('empStatus');
            const res = await fetch('/api/employees', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ fullName, department, cardUid })
            });
            const data = await res.json();
            if (!res.ok) {
                status.className = 'status err';
                status.textContent = data.message;
            } else {
                status.className = 'status ok';
                status.textContent = data.message;
                document.getElementById('empName').value = '';
                document.getElementById('empDept').value = '';
                document.getElementById('empUid').value = '';
                loadEmployees();
                loadWorkTime();
            }
        }

        loadEmployees();
        loadWorkTime();
        loadLogs();
        setInterval(loadWorkTime, 5000);
    </script>
    </body>
    </html>
    """;
}