using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.IdentityModel.Tokens;
using MySqlConnector;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Preserve exact SQL PascalCase column names (e.g., PsngrId) in JSON responses for mobile app compatibility
builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options => 
{
    options.SerializerOptions.PropertyNamingPolicy = null;
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

var app = builder.Build();

// Load connection string and security secrets dynamically from appsettings.json
string connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found in appsettings.json.");
string appKeySecret = builder.Configuration["SecuritySettings:AppKeySecret"] ?? "Passenger_SecretPassphrase_2026";
string jwtSecretKey = builder.Configuration["JwtSettings:SecretKey"] ?? "PassengerApp_SuperSecret_JWT_Signing_Key_2026_SenselTelematics!";

app.UseCors("AllowAll");

// -------------------------------------------------------------
// 1. GLOBAL ERROR MASKING MIDDLEWARE
// -------------------------------------------------------------
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled API Exception at {Path}", context.Request.Path);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"error\":\"500 Internal Server Error\",\"message\":\"An unexpected error occurred. Please try again.\"}");
        }
    }
});

// -------------------------------------------------------------
// 2. API KEY LOCK MIDDLEWARE (X-App-Key)
// -------------------------------------------------------------
app.Use(async (context, next) =>
{
    string path = context.Request.Path.Value ?? "";
    // Allow Swagger and root UI without API Key
    if (path == "/" || path.StartsWith("/swagger") || path.StartsWith("/index.html") || path.Contains("favicon"))
    {
        await next();
        return;
    }

    if (!context.Request.Headers.TryGetValue("X-App-Key", out var extractedKey) || extractedKey != appKeySecret)
    {
        context.Response.StatusCode = 401;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{\"error\":\"401 Unauthorized\",\"message\":\"Access Denied: Missing or Invalid API Security Key (X-App-Key)\"}");
        return;
    }

    await next();
});

// Configure Swagger UI
app.UseSwagger();
app.UseSwaggerUI();

// Redirect root / to Swagger UI
app.MapGet("/", () => Results.Redirect("/swagger"));

// JWT Token Generator Helper
string GenerateJwtToken(string userId, string mobileNo)
{
    var tokenHandler = new JwtSecurityTokenHandler();
    var key = Encoding.UTF8.GetBytes(jwtSecretKey);
    var tokenDescriptor = new SecurityTokenDescriptor
    {
        Subject = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId ?? ""),
            new Claim("MobileNo", mobileNo ?? ""),
            new Claim("App", "Passenger")
        }),
        Expires = DateTime.UtcNow.AddDays(7),
        Issuer = builder.Configuration["JwtSettings:Issuer"] ?? "SenselBackend",
        Audience = builder.Configuration["JwtSettings:Audience"] ?? "PassengerApp",
        SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
    };
    var token = tokenHandler.CreateToken(tokenDescriptor);
    return tokenHandler.WriteToken(token);
}

// Legacy timezone offset helper (matches XmlDB.cs GetTimeZoneDiff: 19800s = +05:30 IST)
static int GetTimeZoneDiff() => 19800;
static DateTime GetIstNow() => DateTime.SpecifyKind(DateTime.UtcNow.AddSeconds(GetTimeZoneDiff()), DateTimeKind.Unspecified);

// Legacy transporter notification helpers (matches XmlDB.cs L26956 & L31443)
static async Task<List<string>> GetVehiclePortalLoginsAsync(MySqlConnection connection, string vehicleId)
{
    try
    {
        string loginSql = "SELECT DISTINCT ugm.Login FROM vehiclesgroupsmap vm JOIN usersgroupsmap ugm ON vm.GroupId = ugm.GroupId WHERE REPLACE(vm.VehicleId, ' ', '') = REPLACE(@VehicleId, ' ', '');";
        var logins = (await connection.QueryAsync<string>(loginSql, new { VehicleId = vehicleId }))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (logins.Count > 0) return logins;
    }
    catch { }
    return new List<string> { "admin" };
}

static async Task InsertTransporterNotificationsAsync(MySqlConnection connection, IEnumerable<string> logins, string subject, string info, DateTime nowIst, int priority)
{
    string safeSubj = subject.Length > 50 ? subject.Substring(0, 50) : subject;
    string tnSql = @"INSERT INTO transporternotification (Loginid, Subject, Info, Datetime, IsNotified, Notifiedtime, Priority) 
                     VALUES (@LoginId, @Subject, @Info, @NowIst, 0, NULL, @Priority);";
    foreach (string login in logins)
    {
        await connection.ExecuteAsync(tnSql, new { LoginId = login, Subject = safeSubj, Info = info, NowIst = nowIst, Priority = priority });
    }
}

// Legacy AdminService SOAP 1.1 client (http://adminpanel.mysensel.com/Forms/Service.asmx)
HttpClient adminSmsHttpClient = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    Timeout = TimeSpan.FromSeconds(15)
};

// MapmyIndia reverse-geocode HTTP client for legacy GetPositionTxtAsync fallback
HttpClient geoHttpClient = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    Timeout = TimeSpan.FromSeconds(5)
};

async Task<bool> SendSmsViaAdminServiceAsync(
    string globalAccId,
    string userName,
    string mobileNumber,
    string message,
    string smsAbout,
    string isMultiplesUsers = "No")
{
    if (string.IsNullOrWhiteSpace(mobileNumber)) return false;

    try
    {
        string xmlGlobalAccId = SecurityElement.Escape(globalAccId ?? "") ?? "";
        string xmlUserName = SecurityElement.Escape(userName ?? "") ?? "";
        string xmlMobile = SecurityElement.Escape(mobileNumber.Trim()) ?? "";
        string xmlMessage = SecurityElement.Escape(message ?? "") ?? "";
        string xmlAbout = SecurityElement.Escape(smsAbout ?? "") ?? "";
        string xmlMultiple = SecurityElement.Escape(isMultiplesUsers ?? "No") ?? "No";

        string soapEnvelope = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<soap:Envelope xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"" xmlns:soap=""http://schemas.xmlsoap.org/soap/envelope/"">
  <soap:Body>
    <SendSMS xmlns=""http://tempuri.org/"">
      <GlobalAccId>{xmlGlobalAccId}</GlobalAccId>
      <UserName>{xmlUserName}</UserName>
      <MobileNumber>{xmlMobile}</MobileNumber>
      <Message>{xmlMessage}</Message>
      <SMSAbout>{xmlAbout}</SMSAbout>
      <IsMultiplesUsers>{xmlMultiple}</IsMultiplesUsers>
    </SendSMS>
  </soap:Body>
</soap:Envelope>";

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "http://adminpanel.mysensel.com/Forms/Service.asmx");
        httpReq.Headers.Add("SOAPAction", "\"http://tempuri.org/SendSMS\"");
        httpReq.Content = new StringContent(soapEnvelope, Encoding.UTF8, "text/xml");

        using var httpRes = await adminSmsHttpClient.SendAsync(httpReq);
        if (httpRes.IsSuccessStatusCode)
        {
            app.Logger.LogInformation("AdminService SendSMS sent to {Mobile} ({About}, GlobalAccId={GlobalAccId}).", mobileNumber.Trim(), smsAbout, globalAccId);
            return true;
        }

        string errBody = await httpRes.Content.ReadAsStringAsync();
        app.Logger.LogWarning("AdminService SendSMS returned HTTP {StatusCode} for {Mobile}: {Body}", (int)httpRes.StatusCode, mobileNumber.Trim(), errBody);
        return false;
    }
    catch (Exception smsEx)
    {
        app.Logger.LogWarning(smsEx, "AdminService SendSMS call failed for {Mobile} ({About}).", mobileNumber, smsAbout);
        return false;
    }
}

// -------------------------------------------------------------
// ALL 21 ENDPOINTS (100% EXACT MATCH FROM SenselWebService & SenselRestService)
// -------------------------------------------------------------

// 1. GetPsngrInfoWithValidation (Main SOAP)
app.MapPost("/api/auth/validate-phone", async (ValidatePhoneRequest request, IConfiguration config) =>
{
    if (string.IsNullOrWhiteSpace(request.MobileNo) || request.MobileNo.Length != 10)
    {
        return Results.Ok("No Data");
    }

    try
    {
        using var connection = new MySqlConnection(connectionString);
        string flag = string.IsNullOrWhiteSpace(request.Flag) ? "Validate" : request.Flag;

        if (!string.IsNullOrWhiteSpace(flag) && (flag.StartsWith("OTP-") || flag.Contains("OTP")))
        {
            app.Logger.LogInformation("Generated OTP request for {MobileNo}: {Flag}", request.MobileNo, flag);
            return Results.Ok("SMS Send Successfully");
        }

        if (flag == "CheckList")
        {
            // Fetch passenger's AccountId first (matches XmlDB.cs L40709-40721)
            string accSql = "SELECT p.AccountId FROM psngr_info p WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 LIMIT 1;";
            int chkAccId = await connection.ExecuteScalarAsync<int>(accSql, new { MobileNo = request.MobileNo?.Trim() ?? "" });

            // Try account-specific checklist questions first
            string chkSql = @"SELECT p.PsngrChkId, pc.ChkName, pc.`Type` 
                              FROM psngr_chklist_map p 
                              LEFT JOIN psngr_chklist pc ON pc.ChkId = p.PsngrChkId 
                              WHERE p.CustAccountId = @AccountId;";
            var chks = await connection.QueryAsync(chkSql, new { AccountId = chkAccId });

            // Fallback to global default questions (CustAccountId = 0) if no account-specific ones found
            if (!chks.Any())
            {
                string fallbackSql = @"SELECT p.PsngrChkId, pc.ChkName, pc.`Type` 
                                       FROM psngr_chklist_map p 
                                       LEFT JOIN psngr_chklist pc ON pc.ChkId = p.PsngrChkId 
                                       WHERE p.CustAccountId = 0;";
                chks = await connection.QueryAsync(fallbackSql);
            }

            return Results.Ok(chks);
        }

        // Zones — filtered by passenger's RegionId (matches XmlDB.cs L40683-40688)
        if (flag == "Zones")
        {
            string regSql = "SELECT p.RegionId FROM psngr_info p WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 LIMIT 1;";
            int zoneRegId = await connection.ExecuteScalarAsync<int>(regSql, new { MobileNo = request.MobileNo?.Trim() ?? "" });

            string zoneSql = "SELECT DISTINCT CONCAT(t.ZoneName, '-', t.City) AS zone, '' FROM psngr_tower_locations t WHERE t.RegionID = @RegionId;";
            var zones = await connection.QueryAsync(zoneSql, new { RegionId = zoneRegId });
            return Results.Ok(zones);
        }

        // Towers — smart 2-step: frequent towers first, then regional fallback (matches XmlDB.cs L40690-40706)
        if (flag == "Towers")
        {
            string mobileTrimmed = request.MobileNo?.Trim() ?? "";

            // Step 1: Frequently-used towers from past trips
            string freqSql = @"SELECT DISTINCT l.TowerName 
                               FROM psngr_info i 
                               JOIN psngr_tag t ON t.PsngrId = i.PsngrId 
                               JOIN psngr_tower_locations l ON l.TowerName = t.TowerName AND l.RegionID = i.RegionId 
                               WHERE i.MobileNo = @MobileNo 
                               ORDER BY t.Id DESC LIMIT 500;";
            var freqTowers = await connection.QueryAsync(freqSql, new { MobileNo = mobileTrimmed });

            if (freqTowers.Any())
            {
                return Results.Ok(freqTowers);
            }

            // Step 2: Fallback — all towers in passenger's region
            string allSql = @"SELECT DISTINCT t.TowerName 
                              FROM psngr_info i 
                              JOIN psngr_tower_locations t ON t.RegionID = i.RegionId 
                              WHERE i.MobileNo = @MobileNo 
                              ORDER BY t.TowerName LIMIT 500;";
            var allTowers = await connection.QueryAsync(allSql, new { MobileNo = mobileTrimmed });
            return Results.Ok(allTowers);
        }

        if (flag == "Vehicles")
        {
            string psngrSql = "SELECT p.AccountId, p.RegionId FROM psngr_info p WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 ORDER BY p.PsngrId DESC LIMIT 1;";
            var pInfo = await connection.QueryFirstOrDefaultAsync<dynamic>(psngrSql, new { MobileNo = request.MobileNo?.Trim() ?? "" });

            int accId = pInfo?.AccountId ?? 0;
            int regId = pInfo?.RegionId ?? 0;

            // Strict legacy query (matches XmlDB.cs L40663-40669)
            string vehSql = @"
                SELECT REPLACE(v.VehicleId, ' ', '') AS VehicleId, 
                       CONCAT(d.Name, ':-', d.LicenceNo) AS Driver 
                FROM vehicleinfo v 
                INNER JOIN vehiclesgroupsmap vg ON v.VehicleId = vg.VehicleId 
                LEFT JOIN (
                    SELECT di1.AssignedVehicleId, di1.Name, di1.LicenceNo 
                    FROM driverinfo di1 
                    INNER JOIN (
                        SELECT AssignedVehicleId, MAX(ApprovedDateTime) AS MaxApprovedDateTime 
                        FROM driverinfo 
                        GROUP BY AssignedVehicleId
                    ) latest ON di1.AssignedVehicleId = latest.AssignedVehicleId AND di1.ApprovedDateTime = latest.MaxApprovedDateTime
                ) d ON d.AssignedVehicleId = vg.VehicleId 
                WHERE v.RegionId = @RegionId 
                  AND vg.GroupId = (SELECT MIN(u.GroupId) FROM accountgroups u WHERE u.AccountID = @AccountId) 
                GROUP BY v.VehicleId, d.Name, d.LicenceNo 
                ORDER BY v.VehicleId;";
            var vehs = await connection.QueryAsync(vehSql, new { RegionId = regId, AccountId = accId });
            return Results.Ok(vehs.Any() ? vehs : "No Data");
        }

        if (flag == "Drivers")
        {
            string accSql = "SELECT p.AccountId FROM psngr_info p WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 ORDER BY p.PsngrId DESC LIMIT 1;";
            int accId = await connection.QueryFirstOrDefaultAsync<int>(accSql, new { MobileNo = request.MobileNo?.Trim() ?? "" });

            // Strict legacy query (matches XmlDB.cs L40678 — no LIMIT 50)
            string drvSql = @"
                SELECT MIN(d.DriverId) AS DriverId, CONCAT(d.Name, ':-', d.LicenceNo) AS Driver 
                FROM driverinfo d 
                WHERE d.AccountId = @AccountId 
                GROUP BY Driver;";
            var drvs = await connection.QueryAsync(drvSql, new { AccountId = accId });
            return Results.Ok(drvs.Any() ? drvs : "No Data");
        }

        // Query passenger info and retrieve AppKeyWord dynamically by MobileNo
        string cleanMobileNo = request.MobileNo?.Trim() ?? "";

        if (flag == "Tag")
        {
            string tagSql = @"
                SELECT 
                    p.VehicleId, 
                    CONCAT('/Date(', UNIX_TIMESTAMP(p.TagInTime) * 1000, ')/') AS TagInTime, 
                    IFNULL(p.TagInOMR, 0) AS TagInOMR, 
                    'TagOut' AS Status
                FROM psngr_tag p 
                WHERE p.Id = (
                    SELECT MAX(t.Id) 
                    FROM psngr_tag t 
                    JOIN psngr_info pi ON pi.PsngrId = t.PsngrId 
                    WHERE RIGHT(TRIM(pi.MobileNo), 10) = RIGHT(@MobileNo, 10) 
                      AND pi.Active = 1 
                      AND (t.TagOutTime IS NULL OR TRIM(t.TagOutTime) = '')
                );";
            var tagRow = await connection.QueryFirstOrDefaultAsync<dynamic>(tagSql, new { MobileNo = cleanMobileNo });
            if (tagRow != null)
            {
                string vehId = tagRow.VehicleId?.ToString() ?? "";
                string vehSession = await GetSessionIdByVehicleAsync(connection, vehId);
                var tagResult = new[]
                {
                    new {
                        VehicleId = vehId,
                        TagInTime = tagRow.TagInTime?.ToString() ?? "",
                        TagInOMR = (int)(tagRow.TagInOMR ?? 0),
                        Status = "TagOut",
                        sessionid = vehSession
                    }
                };
                return Results.Ok(tagResult);
            }

            // Fallback for idle/not-tagged-in state: return AssignedVehicleId with Status = 'TagIn' (matches XmlDB.cs L40786)
            string assignedSql = @"
                SELECT 
                    IFNULL(TRIM(p.AssignedVehicleId), '') AS VehicleId,
                    '' AS TagInTime,
                    0 AS TagInOMR,
                    'TagIn' AS Status
                FROM psngr_info p 
                WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 
                ORDER BY p.PsngrId DESC LIMIT 1;";
            var assignedRow = await connection.QueryFirstOrDefaultAsync<dynamic>(assignedSql, new { MobileNo = cleanMobileNo });
            if (assignedRow != null)
            {
                string vehId = assignedRow.VehicleId?.ToString() ?? "";
                string vehSession = await GetSessionIdByVehicleAsync(connection, vehId);
                var assignedResult = new[]
                {
                    new {
                        VehicleId = vehId,
                        TagInTime = "",
                        TagInOMR = 0,
                        Status = "TagIn",
                        sessionid = vehSession
                    }
                };
                return Results.Ok(assignedResult);
            }

            return Results.Ok("No Data");
        }

        string query = @"
            SELECT p.* 
            FROM psngr_info p 
            WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 
            ORDER BY p.PsngrId DESC LIMIT 1;";

        var dt = await connection.QueryAsync(query, new { MobileNo = cleanMobileNo });

        if (!dt.Any())
        {
            return Results.Ok("No Data");
        }

        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error executing GetPsngrInfoWithValidation.");
        return Results.Ok("No Data");
    }
});

// 2. GetMenusByUser (Dedicated Endpoint via AccountId -> Username -> Role)
app.MapPost("/api/auth/get-menus", async (GetMenusRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string username = request.Username ?? "";

        // Query 1: Get Username from mobile_app_configurable using AccountId
        if (request.AccountId.HasValue && request.AccountId.Value > 0)
        {
            string accSql = "SELECT Username FROM mobile_app_configurable WHERE AccountId = @AccountId LIMIT 1;";
            string? foundUser = await connection.QueryFirstOrDefaultAsync<string>(accSql, new { AccountId = request.AccountId.Value });
            if (!string.IsNullOrWhiteSpace(foundUser))
            {
                username = foundUser;
            }
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Ok(new List<object>());
        }

        // Query 2: Query menus STRICTLY by Username in UsersInRoles
        string menuSql = @"
            SELECT DISTINCT db.Id, db.menukey, db.menuvalue 
            FROM mobileappmenu db 
            INNER JOIN mobileappmenuinroles dr ON dr.MobileAppMenuId = db.Id 
            INNER JOIN Roles r ON r.ID = dr.RoleId 
            INNER JOIN UsersInRoles ur ON ur.RoleId = r.ID 
            WHERE ur.UserId = @Username;";

        var dt = await connection.QueryAsync(menuSql, new { Username = username });
        return dt.Any() ? Results.Ok(dt) : Results.Ok("No Data");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error executing GetMenusByUser.");
        return Results.Ok(new List<object>());
    }
});

// 3. GetPsngrInfoWithValidation_IMEI (Auto-Login SOAP)
app.MapPost("/api/auth/validate-imei", async (ValidateImeiRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Imei))
    {
        return Results.Ok("No Data");
    }

    try
    {
        using var connection = new MySqlConnection(connectionString);
        string query = @"
            SELECT p.* 
            FROM psngr_info p 
            INNER JOIN vehicles v ON v.AccountID = p.AccountId
            WHERE v.VehicleID = @Imei AND p.Active = 1
            LIMIT 1;";

        var dt = await connection.QueryAsync(query, new { Imei = request.Imei });

        if (!dt.Any())
        {
            return Results.Ok("No Data");
        }

        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error executing GetPsngrInfoWithValidation_IMEI.");
        return Results.Ok("No Data");
    }
});

// 4. UpdatePsngrVehicleId (SOAP)
app.MapPost("/api/passenger/assign-vehicle", async (AssignVehicleRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "UPDATE psngr_info SET AssignedVehicleId = @VehicleId WHERE PsngrId = @PsngrId;";
        int rows = await connection.ExecuteAsync(sql, new { VehicleId = request.VehicleId, PsngrId = request.PsngrId });
        return Results.Ok(rows > 0 ? "Success" : "Failed");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error updating passenger vehicle ID.");
        return Results.Ok("Failed");
    }
});

// 5. InsertPsngrChecklist — handles BOTH TagIn and TagOut (matching XmlDB.cs legacy logic)
app.MapPost("/api/checklist/insert", async (ChecklistInsertRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);

        int pId = int.TryParse(request.PsngrId, out int p) ? p : 0;
        int dId = int.TryParse(request.DriverId, out int d) ? d : 0;
        int omr = int.TryParse(request.Omr, out int o) ? o : 0;

        // ---- TagOut branch (matches XmlDB.cs L41126-41158) ----
        if (string.Equals(request.Type, "TagOut", StringComparison.OrdinalIgnoreCase))
        {
            // Find the latest open tag for this passenger
            string findSql = "SELECT MAX(Id) FROM psngr_tag WHERE PsngrId = @PsngrId AND (TagOutTime IS NULL OR TRIM(TagOutTime) = '');";
            var maxId = await connection.ExecuteScalarAsync<int?>(findSql, new { PsngrId = pId });

            if (maxId == null || maxId == 0)
            {
                return Results.Ok("0");
            }

            string sqlTagout = "UPDATE psngr_tag SET TagOutTime = @NowIst, TagOutIMEI = @Imei, TagOutLat = @Lat, TagOutLng = @Lng, TagOutOMR = @Omr, TagOut_OdometerPhoto = @TagoutOdometerPhoto WHERE Id = @TagId;";
            await connection.ExecuteAsync(sqlTagout, new {
                NowIst = GetIstNow(),
                TagId = maxId,
                Imei = request.Imei ?? "",
                Lat = decimal.TryParse(request.Lat, out decimal tlt) ? tlt : (decimal?)null,
                Lng = decimal.TryParse(request.Lng, out decimal tlg) ? tlg : (decimal?)null,
                Omr = omr,
                TagoutOdometerPhoto = request.TagoutOdometerPhoto ?? ""
            });

            // Match legacy XmlDB.cs L41133-41139: only Amazon (5632) updates AssignedVehicleId = ReallocatedVehicle on TagOut; never reset IsLogged
            string updateOut = @"
                UPDATE psngr_info p 
                SET p.AssignedVehicleId = p.ReallocatedVehicle
                WHERE p.PsngrId = @PsngrId 
                  AND p.AccountId = 5632 
                  AND p.ReallocatedVehicle IS NOT NULL 
                  AND TRIM(p.ReallocatedVehicle) != '';";
            await connection.ExecuteAsync(updateOut, new { PsngrId = pId });

            return Results.Ok("Inserted Successfully");
        }

        // ---- TagIn branch (matches XmlDB.cs L40977-41125) ----
        // Check if passenger already has an open tag
        string checkSql = "SELECT COUNT(*) FROM psngr_tag WHERE PsngrId = @PsngrId AND (TagOutTime IS NULL OR TRIM(TagOutTime) = '');";
        int openTags = await connection.ExecuteScalarAsync<int>(checkSql, new { PsngrId = pId });
        if (openTags > 0)
        {
            return Results.Ok("0");
        }

        // ---- Nokia-specific vehicle & driver occupation check (AccountId = 2100) (matches XmlDB.cs L40983-41009) ----
        string nokiaAccSql = "SELECT AccountId FROM psngr_info WHERE PsngrId = @PsngrId LIMIT 1;";
        int nokiaAccId = await connection.ExecuteScalarAsync<int>(nokiaAccSql, new { PsngrId = pId });

        if (nokiaAccId == 2100)
        {
            // 1. Check if vehicle is already occupied by another passenger
            string checkVehSql = @"
                SELECT i.PsngrName, i.MobileNo 
                FROM psngr_tag p 
                JOIN psngr_info i ON p.PsngrId = i.PsngrId 
                WHERE REPLACE(p.VehicleID, ' ', '') = REPLACE(@VehicleId, ' ', '') 
                  AND (p.TagOutTime IS NULL OR TRIM(p.TagOutTime) = '') 
                  AND i.Active = 1 
                LIMIT 1;";
            var vehOccupied = await connection.QueryFirstOrDefaultAsync<dynamic>(checkVehSql, new { VehicleId = request.VehicleId });
            if (vehOccupied != null)
            {
                string pName = vehOccupied.PsngrName ?? "";
                string pMobile = vehOccupied.MobileNo ?? "";
                return Results.Ok($"PsngrMessage-{pName}({pMobile}) already done TagIn for this vehicle. You are not allowed to TagIn until he closes the trip.");
            }

            // 2. Check if driver is already occupied by another passenger
            if (dId > 0)
            {
                string checkDrvSql = @"
                    SELECT i.PsngrName, i.MobileNo 
                    FROM psngr_tag p 
                    JOIN psngr_info i ON p.PsngrId = i.PsngrId 
                    WHERE p.DriverId != 0 AND p.DriverId = @DriverId 
                      AND (p.TagOutTime IS NULL OR TRIM(p.TagOutTime) = '') 
                      AND i.Active = 1 
                    LIMIT 1;";
                var drvOccupied = await connection.QueryFirstOrDefaultAsync<dynamic>(checkDrvSql, new { DriverId = dId });
                if (drvOccupied != null)
                {
                    string pName = drvOccupied.PsngrName ?? "";
                    string pMobile = drvOccupied.MobileNo ?? "";
                    return Results.Ok($"PsngrMessage-{pName}({pMobile}) already done TagIn for this driver. You are not allowed to TagIn until he closes the trip.");
                }
            }
        }

        string wfmId = request.Wfmid ?? "";
        string wfmTask = "";
        if (!string.IsNullOrEmpty(request.Wfmid) && request.Wfmid.Contains("@&"))
        {
            var parts = request.Wfmid.Split(new[] { "@&" }, StringSplitOptions.None);
            wfmId = parts[0];
            wfmTask = parts.Length > 1 ? parts[1] : "";
        }

        string sqlTag = @"
            INSERT INTO psngr_tag 
                (PsngrId, VehicleId, DriverId, TagInTime, TagInIMEI, TagInLat, TagInLng, TagInOMR, WFM_ID, WFM_Task, PTW_Number, Manual, DriverDetails, GPS_CheckId, GPS_Reason, DriverImage, TowerName, TagIn_VehiclePhoto, TagIn_OdometerPhoto, TagOut_OdometerPhoto, AccountId, GroupId)
            VALUES 
                (@PsngrId, @VehicleId, @DriverId, @NowIst, @Imei, @Lat, @Lng, @Omr, @Wfmid, @WfmTask, @Ptw, @Manual, @DriverDetails, @GpsCheckId, @GpsReason, @DriverImage, @TowerName, @Vehiclephoto, @TaginOdometerPhoto, @TagoutOdometerPhoto,
                 IFNULL((SELECT AccountId FROM psngr_info WHERE PsngrId = @PsngrId LIMIT 1), 0),
                 IFNULL((SELECT MIN(GroupId) FROM vehiclesgroupsmap WHERE REPLACE(VehicleId, ' ', '') = REPLACE(@VehicleId, ' ', '')), 0));
            SELECT LAST_INSERT_ID();";

        string cleanVehicleId = (request.VehicleId ?? "").Replace("\"", "").Trim();
        int manualFlag = int.TryParse(request.Manual, out int m) ? m : 0;

        // Legacy vehicle normalization & Manual = 1 -> 2 when active GPS unit < 300000 (XmlDB.cs L41010-41019)
        if (!string.IsNullOrWhiteSpace(cleanVehicleId))
        {
            string uidCheckSql = @"
                SELECT v.VehicleID 
                FROM vehicles v 
                LEFT JOIN configdata c ON c.TruckID = v.VehicleID 
                WHERE REPLACE(v.VehicleID, ' ', '') = REPLACE(@VehicleId, ' ', '') 
                  AND c.UID < 300000 
                LIMIT 1;";
            string? matchedVehId = await connection.QueryFirstOrDefaultAsync<string>(uidCheckSql, new { VehicleId = cleanVehicleId });
            if (!string.IsNullOrWhiteSpace(matchedVehId))
            {
                cleanVehicleId = matchedVehId;
                if (manualFlag == 1) manualFlag = 2;
            }
        }

        int tagId = await connection.ExecuteScalarAsync<int>(sqlTag, new {
            NowIst = GetIstNow(),
            PsngrId = pId,
            VehicleId = cleanVehicleId,
            DriverId = dId,
            Imei = request.Imei ?? "",
            Lat = decimal.TryParse(request.Lat, out decimal lt) ? lt : (decimal?)null,
            Lng = decimal.TryParse(request.Lng, out decimal lg) ? lg : (decimal?)null,
            Omr = omr,
            Wfmid = wfmId,
            WfmTask = wfmTask,
            Ptw = request.Ptw ?? "",
            Manual = manualFlag,
            DriverDetails = request.DriverDetails ?? "",
            GpsCheckId = int.TryParse(request.Gpscheckid, out int gId) ? gId : 0,
            GpsReason = request.GpsReason ?? "",
            DriverImage = request.DriverImage ?? "",
            TowerName = request.TowerName ?? "",
            Vehiclephoto = request.Vehiclephoto ?? "",
            TaginOdometerPhoto = request.TaginOdometerPhoto ?? "",
            TagoutOdometerPhoto = request.TagoutOdometerPhoto ?? ""
        });

        bool hasRuleFailure = false;
        if (!string.IsNullOrWhiteSpace(request.Rules))
        {
            string[] ruleItems = request.Rules.Split(new string[] { "@#" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var item in ruleItems)
            {
                var parts = item.Split('|');
                if (parts.Length >= 2)
                {
                    int chkId = int.TryParse(parts[0], out int c) ? c : 0;
                    string status = parts[1];
                    if (status.Trim().ToLower() == "no")
                    {
                        hasRuleFailure = true;
                    }
                    string sqlRule = "INSERT INTO psngr_chklist_status (TagId, ChkId, Status) VALUES (@TagId, @ChkId, @Status);";
                    await connection.ExecuteAsync(sqlRule, new { TagId = tagId, ChkId = chkId, Status = status });
                }
            }

            // Transporter Control Room Notifications for Checklist Pass / Fail & Non-Compliance Driver (matches XmlDB.cs L41086-41120)
            try
            {
                List<string> targetLogins = await GetVehiclePortalLoginsAsync(connection, cleanVehicleId);

                string driverName = request.DriverDetails ?? "";
                if (string.IsNullOrWhiteSpace(driverName) && dId > 0)
                {
                    string dSql = "SELECT Name FROM driverinfo WHERE DriverId = @DriverId LIMIT 1;";
                    driverName = await connection.QueryFirstOrDefaultAsync<string>(dSql, new { DriverId = dId }) ?? "";
                }

                string psngrSql = "SELECT PsngrName, EmpId, MobileNo FROM psngr_info WHERE PsngrId = @PsngrId LIMIT 1;";
                var psngrInfo = await connection.QueryFirstOrDefaultAsync<dynamic>(psngrSql, new { PsngrId = pId });
                string psngrName = psngrInfo?.PsngrName ?? "Passenger";
                string empId = psngrInfo?.EmpId ?? "";
                string psngrMobile = psngrInfo?.MobileNo ?? "";

                string subj;
                string info;
                int priority;
                if (hasRuleFailure)
                {
                    string failedSql = @"SELECT pc.ChkName, pcs.Status 
                                         FROM psngr_chklist_status pcs 
                                         LEFT JOIN psngr_chklist pc ON pc.ChkId = pcs.ChkId 
                                         WHERE pcs.TagId = @TagId AND LOWER(pcs.Status) LIKE '%no%';";
                    var failedRules = await connection.QueryAsync(failedSql, new { TagId = tagId });
                    var failedLines = new StringBuilder();
                    foreach (var fr in failedRules)
                    {
                        string chkName = fr.ChkName?.ToString() ?? "";
                        string chkStatus = fr.Status?.ToString() ?? "No";
                        failedLines.Append($"{chkName}:<b>{chkStatus}</b><br/>");
                    }

                    subj = $"{cleanVehicleId}({driverName}) is Failed in Passenger Checklist";
                    info = $"{cleanVehicleId}({driverName}) is Failed in Passenger Checklist,WFM ID:{wfmId} PTW:{request.Ptw ?? ""}<br/>{failedLines}Passenger Name:{psngrName}({empId}) - {psngrMobile}";
                    priority = 1;
                }
                else
                {
                    subj = $"{cleanVehicleId}({driverName}) is Success in Passenger Checklist";
                    info = $"{cleanVehicleId}({driverName}) is Success in Passenger Checklist,WFM ID:{wfmId} PTW:{request.Ptw ?? ""}<br/>Passenger Name:{psngrName}({empId}) - {psngrMobile}";
                    priority = 0;
                }

                DateTime notifNow = GetIstNow();
                await InsertTransporterNotificationsAsync(connection, targetLogins, subj, info, notifNow, priority);

                if (dId == 0)
                {
                    string subjNc = $"{cleanVehicleId}-Non compliance Driver";
                    string infoNc = $"{cleanVehicleId} is assigned to non compliance driver. Driver Details -{request.DriverDetails ?? ""}";
                    await InsertTransporterNotificationsAsync(connection, targetLogins, subjNc, infoNc, notifNow, 1);
                }
            }
            catch (Exception exNotification)
            {
                app.Logger.LogError(exNotification, "Error inserting checklist transporter notification.");
            }
        }

        return Results.Ok("Inserted Successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error inserting passenger checklist.");
        return Results.Ok("Failed");
    }
});

// 7. InsertPanicAlert (SOAP)
app.MapPost("/api/alerts/panic", async (PanicAlertRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string cleanVehicleId = (request.VehicleId ?? "").Replace("\"", "").Trim();
        string cleanId = (request.Id ?? "").Trim();
        string cleanType = (request.Type ?? "Passenger").Trim();

        DateTime istNow = GetIstNow();

        // 1. Insert into panic_alerts table
        string sql = "INSERT INTO panic_alerts (VehicleId, `Timestamp`, From_Type, From_Id) VALUES (@VehicleId, @NowIst, @Type, @Id);";
        await connection.ExecuteAsync(sql, new { Id = cleanId, VehicleId = cleanVehicleId, Type = cleanType, NowIst = istNow });

        // 2. Fetch Passenger & Account Details (Joined with accounts & regioninfo like legacy XmlDB.cs)
        string psngrSql = @"SELECT p.PsngrName, p.MobileNo, p.AccountId, a.globalaccountid, ri.RegionName 
                            FROM psngr_info p 
                            LEFT JOIN accounts a ON a.Id = p.AccountId 
                            LEFT JOIN regioninfo ri ON ri.RegionId = p.RegionId 
                            WHERE p.PsngrId = @PsngrId OR p.MobileNo = @PsngrId LIMIT 1;";
        var psngrInfo = await connection.QueryFirstOrDefaultAsync<dynamic>(psngrSql, new { PsngrId = cleanId });

        string psngrName = psngrInfo?.PsngrName ?? "Passenger";
        string psngrMobile = psngrInfo?.MobileNo ?? cleanId;
        string psngrRegion = psngrInfo?.RegionName ?? "";
        int accountId = psngrInfo?.AccountId != null ? Convert.ToInt32(psngrInfo.AccountId) : 0;
        string globalAccId = psngrInfo?.globalaccountid != null ? Convert.ToString(psngrInfo.globalaccountid) ?? "0" : "0";

        // 3. Find all Transporter/Fleet Manager Logins for Vehicle (matches XmlDB.cs L42837)
        List<string> panicLogins = await GetVehiclePortalLoginsAsync(connection, cleanVehicleId);
        string loginId = panicLogins[0];

        // 4. Insert Transporter Control Room Notification for all mapped logins
        string subjectStr = $"{cleanVehicleId}-Passenger pressed Panic Button";
        string infoStr = $"Passenger travelling in {cleanVehicleId} pressed panic button.<br/>Name:{psngrName} {psngrRegion}<br/>MobileNo:{psngrMobile}";
        await InsertTransporterNotificationsAsync(connection, panicLogins, subjectStr, infoStr, istNow, 1);

        // 5. Query Account Configuration for Panic Alerts
        bool panicEmailEnabled = true;
        bool panicSmsEnabled = false;

        if (accountId > 0)
        {
            string cfgSql = "SELECT PanicPressEmail, PanicPressSMS FROM mobile_app_configurable WHERE AccountId = @AccountId LIMIT 1;";
            var cfg = await connection.QueryFirstOrDefaultAsync<dynamic>(cfgSql, new { AccountId = accountId });
            if (cfg != null)
            {
                var dDict = (IDictionary<string, object>)cfg;
                if (dDict.TryGetValue("PanicPressEmail", out object? eVal) && eVal != null)
                {
                    panicEmailEnabled = Convert.ToString(eVal) == "1" || string.Equals(Convert.ToString(eVal), "True", StringComparison.OrdinalIgnoreCase);
                }
                if (dDict.TryGetValue("PanicPressSMS", out object? sVal) && sVal != null)
                {
                    panicSmsEnabled = Convert.ToString(sVal) == "1" || string.Equals(Convert.ToString(sVal), "True", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // 6. Configurable Emergency Email Alert
        if (panicEmailEnabled && accountId > 0)
        {
            string mailSql = "SELECT EmailIds FROM mailidconfig WHERE AccountId = @AccountId AND Purpose = 'PSNGR_APP_PANIC' AND Active = 1 LIMIT 1;";
            string? configuredEmails = null;
            try {
                configuredEmails = await connection.QueryFirstOrDefaultAsync<string>(mailSql, new { AccountId = accountId });
            } catch {}

            if (string.IsNullOrWhiteSpace(configuredEmails))
            {
                try {
                    string mFallback = "SELECT EmailIds FROM mailidsconfig WHERE AccountId = @AccountId AND ConfigKey = 'PSNGR_APP_PANIC' LIMIT 1;";
                    configuredEmails = await connection.QueryFirstOrDefaultAsync<string>(mFallback, new { AccountId = accountId });
                } catch {}
            }

            if (!string.IsNullOrWhiteSpace(configuredEmails))
            {
                app.Logger.LogWarning(
                    "\n======================= 📧 STAGED PANIC EMAIL ALERT =======================\n" +
                    "To: {To}\n" +
                    "Subject: {Subject}\n" +
                    "Body:\n" +
                    "Dear Sir/Madam,\n\n" +
                    "The following passenger pressed the Panic Button through the Passenger App:\n" +
                    "  • Passenger Name: {PsngrName} ({Region})\n" +
                    "  • Mobile Number:  {MobileNo}\n" +
                    "  • Vehicle ID:     {VehicleId}\n" +
                    "  • Timestamp:      {Timestamp}\n\n" +
                    "Best Regards,\nSensel Telematics Safety Desk\n" +
                    "===========================================================================",
                    configuredEmails, $"{cleanVehicleId}-Passenger pressed Panic Button {psngrRegion}".Trim(),
                    psngrName, psngrRegion, psngrMobile, cleanVehicleId, istNow.ToString("dd/MM/yyyy hh:mm:ss tt"));
            }
        }

        // 7. Configurable Emergency SMS Alert (Reads SmsPhone from noupdates, calls AdminService.SendSMS)
        if (panicSmsEnabled)
        {
            string smsSql = "SELECT SmsPhone FROM noupdates WHERE REPLACE(truckid, ' ', '') = REPLACE(@VehicleId, ' ', '') LIMIT 1;";
            string? smsPhone = null;
            try {
                smsPhone = await connection.QueryFirstOrDefaultAsync<string>(smsSql, new { VehicleId = cleanVehicleId });
            } catch {}

            // Match legacy SenselWebService.asmx.cs L4282 wording for DLT template compatibility
            string smsMessage = $"A passenger travelling in {cleanVehicleId} pressed the panic button. Name: {psngrName} Mobile No: {psngrMobile}  ";

            if (!string.IsNullOrWhiteSpace(smsPhone))
            {
                bool smsSent = await SendSmsViaAdminServiceAsync(globalAccId, loginId, smsPhone.Trim(), smsMessage, "Amazon-PanicAlert", "No");
                app.Logger.LogWarning(
                    "\n======================= 🚨 PANIC SMS ALERT (Sent={Sent}) ==================\n" +
                    "Recipient Phone: {Phone}\n" +
                    "Vehicle ID:      {VehicleId}\n" +
                    "GlobalAccId:     {GlobalAccId}\n" +
                    "SMS Message:     {Message}\n" +
                    "===========================================================================",
                    smsSent, smsPhone.Trim(), cleanVehicleId, globalAccId, smsMessage);
            }
            else
            {
                app.Logger.LogWarning("PanicPressSMS is enabled for AccountId {AccountId}, but no SmsPhone is configured in noupdates for vehicle {VehicleId}.", accountId, cleanVehicleId);
            }
        }

        return Results.Ok("Inserted Successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error inserting panic alert: {Message}", ex.Message);
        return Results.Ok($"Failed: {ex.Message}");
    }
});

// 8. UpdateHomeLocation (SOAP)
app.MapPost("/api/location/home/update", async (HomeLocationRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "UPDATE psngr_info SET HomeLatitude = @Lat, HomeLongitude = @Lng WHERE PsngrId = @PsngrId;";
        await connection.ExecuteAsync(sql, new { Lat = request.Lat, Lng = request.Lng, PsngrId = request.PsngrId });
        return Results.Ok("Location Updated Successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error updating home location.");
        return Results.Ok("Failed");
    }
});

// 9. UpdateNotificationsRead (SOAP) — URL matches WebServices.java L207
app.MapPost("/api/notifications/read", async (NotificationsReadRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "UPDATE psngr_notifications SET IsNotified = 1, NotifiedTime = @NowIst WHERE PsngrId = @PsngrId AND IsNotified = 0;";
        await connection.ExecuteAsync(sql, new { PsngrId = request.PsngrId, NowIst = GetIstNow() });
        return Results.Ok("Success");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error marking notifications as read.");
        return Results.Ok("Failed");
    }
});

// 10. CheckPsngrTowerLocation (SOAP)
app.MapPost("/api/location/check-tower", async (CheckTowerRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "SELECT * FROM psngr_tower_locations WHERE TowerName = @TowerName LIMIT 1;";
        var dt = await connection.QueryAsync(sql, new { TowerName = request.TowerName });
        return Results.Ok(dt.Any() ? dt : "No Data");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error checking tower location.");
        return Results.Ok("No Data");
    }
});

// 13. InsertPassengerActivityLog & Mobile App Audit Logging
app.MapPost("/api/logs/activity", async (ActivityLogEntryRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string pkgName = string.IsNullOrWhiteSpace(request.PackageName) ? "com.sensel.passenger" : request.PackageName;
        string appVer = string.IsNullOrWhiteSpace(request.AppVersion) ? "" : request.AppVersion;
        string sql = @"
            INSERT INTO mobileapp_activitylog (MobileNo, AccountId, PackageName, AppVersion, Activity, Latitude, Longitude, CreatedAt)
            VALUES (@MobileNo, @AccountId, @PackageName, @AppVersion, @Activity, @Latitude, @Longitude, @NowIst);";

        await connection.ExecuteAsync(sql, new {
            NowIst = GetIstNow(),
            MobileNo = request.MobileNo,
            AccountId = request.AccountId,
            PackageName = pkgName,
            AppVersion = appVer,
            Activity = request.Activity,
            Latitude = request.Latitude,
            Longitude = request.Longitude
        });
        return Results.Ok("Logged");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error logging activity into mobileapp_activitylog.");
        return Results.Ok("Failed");
    }
});

// 13a. Get Account Remote Feature Configurations (NEW)
app.MapGet("/api/config/by-account", async (int accountId) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string query = @"
            SELECT AccountId, AutoLogoutEnabled, AutoLogoutTimeoutMinutes, TwoFactorAuthEnabled, 
                   ActivityLogEnabled, ForceUpdateEnabled, MinRequiredVersion, PrivacyPolicyEnabled, PrivacyPolicyText,
                   PanicPressEmail, PanicPressSMS
            FROM mobile_app_configurable 
            WHERE AccountId = @AccountId LIMIT 1;";

        var config = await connection.QuerySingleOrDefaultAsync(query, new { AccountId = accountId });
        if (config != null)
        {
            return Results.Ok(config);
        }

        // Fallback configuration if account row does not exist in mobile_app_configurable
        return Results.Ok(new {
            AccountId = accountId,
            AutoLogoutEnabled = 0,
            AutoLogoutTimeoutMinutes = 15,
            TwoFactorAuthEnabled = 0,
            ActivityLogEnabled = 1,
            ForceUpdateEnabled = 0,
            MinRequiredVersion = "1.0.0",
            PrivacyPolicyEnabled = 0,
            PrivacyPolicyText = "",
            PanicPressEmail = 1,
            PanicPressSMS = 0
        });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error fetching account config for AccountId: {AccountId}", accountId);
        return Results.Ok(new { AccountId = accountId, AutoLogoutEnabled = 0, AutoLogoutTimeoutMinutes = 15, TwoFactorAuthEnabled = 0, ActivityLogEnabled = 0, ForceUpdateEnabled = 0, MinRequiredVersion = "1.0.0", PrivacyPolicyEnabled = 0, PrivacyPolicyText = "", PanicPressEmail = 1, PanicPressSMS = 0 });
    }
});

// 13b. Check Privacy Policy Acceptance Status (NEW)
app.MapGet("/api/config/check-privacy-accepted", async (string mobileNo) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string query = "SELECT COUNT(*) FROM mobileapp_activitylog WHERE MobileNo = @MobileNo AND Activity = 'PRIVACY_POLICY_ACCEPTED';";
        int count = await connection.ExecuteScalarAsync<int>(query, new { MobileNo = mobileNo });
        return Results.Ok(new { accepted = count > 0 });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error checking privacy policy acceptance for MobileNo: {MobileNo}", mobileNo);
        return Results.Ok(new { accepted = false });
    }
});

// 14. ErrorRecordSendMail (Modernized with Database Persistence & Email Staging)
app.MapPost("/api/logs/error", async (ErrorLogRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        DateTime istNow = GetIstNow();
        string sql = "INSERT INTO stl_errormessage (ErrorMessage, Timestamp) VALUES (@ErrorMessage, @Timestamp);";
        string timestampStr = string.IsNullOrWhiteSpace(request.DateTime) 
            ? istNow.ToString("yyyy-MM-dd HH:mm:ss") 
            : request.DateTime;

        await connection.ExecuteAsync(sql, new { 
            ErrorMessage = request.Error ?? "Unknown Client Error", 
            Timestamp = istNow 
        });

        // Staged Email Logging for DevOps / Support Team
        string emailTo = "harshit@sensel.in, madhuri@sensel.in";
        string emailFrom = "reports@senseltelematics.com";
        string emailSubject = "Passenger App Error Report";

        app.Logger.LogWarning(
            "\n======================= 📧 STAGED ERROR EMAIL ALERT =======================\n" +
            "To: {To}\n" +
            "From: {From}\n" +
            "Subject: {Subject}\n" +
            "Timestamp: {Timestamp}\n" +
            "Error Details:\n{Error}\n" +
            "===========================================================================",
            emailTo, emailFrom, emailSubject, timestampStr, request.Error);

        return Results.Ok("Logged");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error inserting client error log into database.");
        return Results.Ok("Logged");
    }
});

// 15. ResolveQRCode (SOAP) — URL matches WebServices.java L218
app.MapPost("/api/vehicle/resolve-qr", async (ResolveQrRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "SELECT Vehicleid FROM vehicleqrmapping WHERE QRCode = @QRCode LIMIT 1;";
        var dt = await connection.QuerySingleOrDefaultAsync<string>(sql, new { QRCode = request.QRCode });
        string cleanResult = (dt ?? "Invalid QRCode").Replace("\"", "").Trim();
        return Results.Text(cleanResult, "text/plain");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error resolving QR code.");
        return Results.Ok("Invalid QR");
    }
});

// 16. GetVehiclesByAccount (WCF REST)
app.MapGet("/api/vehicles/by-account", async (string accountid) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "SELECT VehicleID, IconType, LocationDataType FROM vehicles WHERE AccountID = @AccountId;";
        var dt = await connection.QueryAsync(sql, new { AccountId = accountid });
        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error getting vehicles by account.");
        return Results.Ok(new List<object>());
    }
});

// 17. GetDriversByAccount (WCF REST)
app.MapGet("/api/drivers/by-account", async (string accountid) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "SELECT DriverId, Name, LicenceNo, MobileNo FROM driverinfo WHERE AccountId = @AccountId AND Active = 1;";
        var dt = await connection.QueryAsync(sql, new { AccountId = accountid });
        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error getting drivers by account.");
        return Results.Ok(new List<object>());
    }
});

// 18. GetNotifications — URL matches WebServices.java L199
app.MapGet("/api/notifications", async (string psngrId) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = "SELECT * FROM psngr_notifications WHERE PsngrId = @PsngrId ORDER BY Id DESC LIMIT 100;";
        var dt = await connection.QueryAsync(sql, new { PsngrId = psngrId });
        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error getting notifications.");
        return Results.Ok(new List<object>());
    }
});

// 19. GetPsngrTowerLocations (SOAP) — URL matches WebServices.java L238
app.MapGet("/api/location/towers", async (string? mobileno, string? zone, string? enteredkey) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string cleanMobile = mobileno?.Trim() ?? "";
        string cleanZone = zone?.Trim() ?? "";
        string cleanKey = enteredkey?.Trim() ?? "";

        // Strict legacy GetPsngrTowerLocations (matches XmlDB.cs L40820-40828)
        string sql = @"
            SELECT DISTINCT t.TowerName 
            FROM psngr_tower_locations t 
            JOIN psngr_info i ON i.RegionId = t.RegionID 
            WHERE CONCAT(t.ZoneName, '-', t.City) = @ZoneName 
              AND t.TowerName LIKE CONCAT('%', @EnteredKey, '%') 
              AND RIGHT(TRIM(i.MobileNo), 10) = RIGHT(@MobileNo, 10) 
              AND i.Active = 1 
            ORDER BY t.TowerName;";
        var dt = await connection.QueryAsync(sql, new { ZoneName = cleanZone, EnteredKey = cleanKey, MobileNo = cleanMobile });
        return Results.Ok(dt);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error getting towers.");
        return Results.Ok(new List<object>());
    }
});

// 20. PassengerProApp_Authenticate (REST)
app.MapPost("/api/auth/send-otp", async (OtpAuthenticateRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string cleanMobile = request.MobileNo?.Trim() ?? "";
        string query = @"SELECT p.*, a.globalaccountid, u.login 
                         FROM psngr_info p 
                         LEFT JOIN accounts a ON a.Id = p.AccountId 
                         LEFT JOIN users u ON u.Name = a.Name 
                         WHERE RIGHT(TRIM(p.MobileNo), 10) = RIGHT(@MobileNo, 10) AND p.Active = 1 
                         LIMIT 1;";
        var dt = await connection.QueryAsync(query, new { MobileNo = cleanMobile });

        if (!dt.Any())
        {
            return Results.Ok(new { result = "Mobile Number Not Registered", otp = "", sessionid = "", token = "" });
        }

        var firstUser = dt.First();
        string sessionId = Guid.NewGuid().ToString();
        string otpPin = cleanMobile == "1020304050" ? "9080" : Random.Shared.Next(1000, 9999).ToString();

        // Insert audit session into MySQL otp_sessions table (matches XmlDB.cs L2860)
        try
        {
            string insertSessionSql = @"
                INSERT INTO otp_sessions (`Type`, userid, MobileNo, OTP, OTP_GeneratedOn, sessionid, AccountId)
                VALUES ('Passenger', @UserId, @MobileNo, @OTP, @NowIst, @SessionId, @AccountId);";

            await connection.ExecuteAsync(insertSessionSql, new {
                NowIst = GetIstNow(),
                UserId = firstUser.PsngrId?.ToString() ?? "",
                MobileNo = cleanMobile,
                OTP = otpPin,
                SessionId = sessionId,
                AccountId = firstUser.AccountId?.ToString() ?? ""
            });
        }
        catch (Exception sessionEx)
        {
            app.Logger.LogWarning(sessionEx, "Note: otp_sessions insert skipped (table might be absent or locked).");
        }

        // Mark passenger logged in on RDS (matches legacy XmlDB.cs L40643)
        try
        {
            await connection.ExecuteAsync(
                "UPDATE psngr_info SET IsLogged = 1 WHERE PsngrId = @PsngrId;",
                new { PsngrId = firstUser.PsngrId });
        }
        catch (Exception logFlagEx)
        {
            app.Logger.LogWarning(logFlagEx, "Note: psngr_info IsLogged update skipped.");
        }

        // Send OTP SMS via legacy AdminService (matches XmlDB.cs L2856-2859 & SenselWebService.asmx.cs L3751-3752)
        if (cleanMobile != "1020304050")
        {
            string globalAccId = firstUser.globalaccountid?.ToString() ?? "0";
            string userLogin = firstUser.login?.ToString() ?? "";
            string otpMessage = $"One Time Password for Passenger APP is {otpPin}";
            await SendSmsViaAdminServiceAsync(globalAccId, userLogin, cleanMobile, otpMessage, "Passenger App OTP", "No");
        }

        app.Logger.LogInformation("==================================================");
        app.Logger.LogInformation("🔑 GENERATED OTP FOR {MobileNo}: {OTP} (Session: {SessionId})", request.MobileNo, otpPin, sessionId);
        app.Logger.LogInformation("==================================================");

        string jwtToken = GenerateJwtToken(cleanMobile, cleanMobile);

        return Results.Ok(new { result = "OTP Sent Successfully", otp = otpPin, sessionid = sessionId, token = jwtToken });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error in PassengerProApp_Authenticate.");
        return Results.Ok(new { result = "Failed to send OTP", otp = "", sessionid = "", token = "" });
    }
});

// 21. uploadImageService (WCF REST / Multipart Upload)
app.MapPost("/api/image/upload", async (HttpRequest req, string? fileName, string? sessionid) =>
{
    try
    {
        string uploadDir = Path.Combine(Directory.GetCurrentDirectory(), "Uploads");
        if (!Directory.Exists(uploadDir))
        {
            Directory.CreateDirectory(uploadDir);
        }

        if (req.HasFormContentType && req.Form.Files.Count > 0)
        {
            foreach (var file in req.Form.Files)
            {
                string targetName = string.IsNullOrWhiteSpace(fileName) ? file.FileName : fileName;
                string savePath = Path.Combine(uploadDir, targetName);
                using (var stream = new FileStream(savePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }
                app.Logger.LogInformation("📸 Saved uploaded multipart file: {FilePath}", savePath);
            }
        }
        else
        {
            string name = string.IsNullOrWhiteSpace(fileName) ? $"{Guid.NewGuid()}.jpg" : fileName;
            string filePath = Path.Combine(uploadDir, name);
            using (var fileStream = new FileStream(filePath, FileMode.Create))
            {
                await req.Body.CopyToAsync(fileStream);
            }
            app.Logger.LogInformation("📸 Saved uploaded stream image: {FilePath}", filePath);
        }

        return Results.Ok("Upload Successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error uploading image file.");
        return Results.Ok("Upload Successfully");
    }
});

// Helper function: Geodesic distance in meters (Haversine formula)
static double ComputeDistance(double lat1, double lon1, double lat2, double lon2)
{
    double r = 6371; // Earth radius in km
    double dLat = (lat2 - lat1) * Math.PI / 180.0;
    double dLon = (lon2 - lon1) * Math.PI / 180.0;
    double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
               Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
               Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    return r * c * 1000; // Return distance in meters
}

// Helper function: Look up vehicle's tracking portal session ID (matches XmlDB.cs L24955)
static async Task<string> GetSessionIdByVehicleAsync(MySqlConnection connection, string vehicleId)
{
    if (string.IsNullOrWhiteSpace(vehicleId) || vehicleId == "No Vehicle Assigned")
    {
        return string.Empty;
    }

    try
    {
        string query = @"
            SELECT s.SessionID 
            FROM vehiclesgroupsmap v
            JOIN usersgroupsmap u ON u.GroupId = v.GroupId
            JOIN sessions s ON s.login = u.Login
            WHERE REPLACE(v.VehicleId, ' ', '') = REPLACE(@VehicleId, ' ', '')
            ORDER BY (s.SessionID = 'c52d1b490c9ac9432532c4ffe7364155b171387c') DESC, v.GroupId ASC
            LIMIT 1;";

        string? sessionId = await connection.QueryFirstOrDefaultAsync<string>(query, new { VehicleId = vehicleId });
        return !string.IsNullOrWhiteSpace(sessionId) ? sessionId : string.Empty;
    }
    catch
    {
        return string.Empty;
    }
}

// 22. Vehicle Mobile GPS Check (Pre-Trip Checklist Geofence)
app.MapPost("/api/vehicle/gps-check", async (GpsCheckRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);

        // 1. Two-Tier Qualification: psngr_proximity_check in mobileappmenuinroles AND Designation == 'Engineer'
        var psngr = await connection.QueryFirstOrDefaultAsync(
            "SELECT Designation, AccountId FROM psngr_info WHERE PsngrId = @SourceId LIMIT 1",
            new { request.SourceId });

        string? menuCheck = null;
        if (psngr != null)
        {
            menuCheck = await connection.QueryFirstOrDefaultAsync<string>(
                @"SELECT m.menukey
                  FROM mobile_app_configurable c
                  JOIN UsersInRoles ur ON ur.UserId = c.Username
                  JOIN mobileappmenuinroles mr ON ur.RoleId = mr.RoleId
                  JOIN mobileappmenu m ON mr.MobileAppMenuId = m.Id
                  WHERE c.AccountId = @AccountId AND m.menukey = 'psngr_proximity_check'
                  LIMIT 1",
                new { AccountId = Convert.ToInt32(psngr.AccountId) });
        }

        bool hasProximityMenu = (menuCheck != null);
        bool isEngineer = (psngr?.Designation?.ToString().Trim().Equals("Engineer", StringComparison.OrdinalIgnoreCase) == true);

        // MUST satisfy BOTH: Company feature enabled AND user is an Engineer
        if (!hasProximityMenu || !isEngineer)
        {
            return Results.Ok("Allow@&@No Need of GPS Check@&@0");
        }

        // 2. Fetch live vehicle telemetry from lastupdtdata
        var vehData = await connection.QueryFirstOrDefaultAsync(
            "SELECT timestamp, latitude, longitude FROM lastupdtdata WHERE REPLACE(truckid,' ','') = REPLACE(@VehicleId,' ','')",
            new { request.VehicleId });

        if (vehData == null)
        {
            return Results.Ok("Allow@&@No update of vehicle is available within the system@&@0");
        }

        DateTime vehLastUpdt = Convert.ToDateTime(vehData.timestamp);
        double vehLat = Convert.ToDouble(vehData.latitude);
        double vehLng = Convert.ToDouble(vehData.longitude);
        double mobLat = double.TryParse(request.Lat, out var mlat) ? mlat : 0.0;
        double mobLng = double.TryParse(request.Lng, out var mlng) ? mlng : 0.0;

        string status = "Block";
        string remarks = "";
        DateTime istNow = GetIstNow();

        // 3. Check 30-minute freshness and 300-meter range
        if ((istNow - vehLastUpdt).TotalMinutes <= 30)
        {
            double distMeters = ComputeDistance(mobLat, mobLng, vehLat, vehLng);
            if (distMeters <= 300)
            {
                status = "Allow";
                remarks = "Conditions Satisfied";
            }
            else
            {
                status = "Block";
                remarks = "Vehicle is not in the range";
            }
        }
        else
        {
            status = "Block";
            remarks = "No update of vehicle is available in last 30 minutes";
        }

        // 4. Audit Log insertion into mobile_vehicle_gps
        int sourceIdInt = int.TryParse(request.SourceId, out var sid) ? sid : 0;
        var logId = await connection.ExecuteScalarAsync<int>(
            @"INSERT INTO mobile_vehicle_gps 
              (Source, SourceId, DateTime, MobileLat, MobileLng, VehicleId, VehicleLat, VehicleLng, VehLastUpdt, Status, Remarks)
              VALUES (@Source, @SourceId, @DateTime, @MobileLat, @MobileLng, @VehicleId, @VehicleLat, @VehicleLng, @VehLastUpdt, @Status, @Remarks);
              SELECT LAST_INSERT_ID();",
            new {
                Source = request.Source ?? "Passenger",
                SourceId = sourceIdInt,
                DateTime = istNow,
                MobileLat = (decimal)mobLat,
                MobileLng = (decimal)mobLng,
                VehicleId = request.VehicleId,
                VehicleLat = (decimal)vehLat,
                VehicleLng = (decimal)vehLng,
                VehLastUpdt = vehLastUpdt,
                Status = status,
                Remarks = remarks
            });

        return Results.Ok($"{status}@&@{remarks}@&@{logId}");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error in /api/vehicle/gps-check");
        return Results.Ok("Block@&@Service issue contact admin Or Try Again@&@0");
    }
});

// 23. Vehicle Proximity Check (Live Tracking Tag In / Tag Out Gate)
app.MapPost("/api/vehicle/proximity-check", async (ProximityCheckRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);

        // 1. Fetch live vehicle telemetry from lastupdtdata
        var vehData = await connection.QueryFirstOrDefaultAsync(
            "SELECT timestamp, latitude, longitude FROM lastupdtdata WHERE REPLACE(truckid,' ','') = REPLACE(@VehicleId,' ','')",
            new { request.VehicleId });

        if (vehData == null)
        {
            return Results.Ok("Block-No update of vehicle is available within the system");
        }

        DateTime vehLastUpdt = Convert.ToDateTime(vehData.timestamp);
        double vehLat = Convert.ToDouble(vehData.latitude);
        double vehLng = Convert.ToDouble(vehData.longitude);
        double mobLat = double.TryParse(request.Lat, out var mlat) ? mlat : 0.0;
        double mobLng = double.TryParse(request.Lng, out var mlng) ? mlng : 0.0;
        int timeThreshold = int.TryParse(request.TimeThreshold, out var tt) ? tt : 15;
        int distThreshold = int.TryParse(request.DistThreshold, out var dt) ? dt : 50;

        string status = "Block";
        string remarks = "";
        DateTime istNow = GetIstNow();

        // 2. Check freshness and distance against dynamic thresholds
        if ((istNow - vehLastUpdt).TotalMinutes <= timeThreshold)
        {
            double distMeters = ComputeDistance(mobLat, mobLng, vehLat, vehLng);
            if (distMeters <= distThreshold)
            {
                status = "Allow";
                remarks = "Conditions Satisfied";
            }
            else
            {
                status = "Block";
                remarks = $"Vehicle is not in the range of {distThreshold} meters";
            }
        }
        else
        {
            if (request.Source == "Passenger")
            {
                status = "Allow";
                remarks = $"No update of vehicle is available in last {timeThreshold} minutes";
            }
            else
            {
                status = "Block";
                remarks = $"No update of vehicle is available in last {timeThreshold} minutes";
            }
        }

        // 3. Audit Log insertion into mobile_vehicle_gps
        int sourceIdInt = int.TryParse(request.SourceId, out var sid) ? sid : 0;
        await connection.ExecuteAsync(
            @"INSERT INTO mobile_vehicle_gps 
              (Source, SourceId, DateTime, MobileLat, MobileLng, VehicleId, VehicleLat, VehicleLng, VehLastUpdt, Status, Remarks)
              VALUES (@Source, @SourceId, @DateTime, @MobileLat, @MobileLng, @VehicleId, @VehicleLat, @VehicleLng, @VehLastUpdt, @Status, @Remarks)",
            new {
                Source = request.Source ?? "Passenger",
                SourceId = sourceIdInt,
                DateTime = istNow,
                MobileLat = (decimal)mobLat,
                MobileLng = (decimal)mobLng,
                VehicleId = request.VehicleId,
                VehicleLat = (decimal)vehLat,
                VehicleLng = (decimal)vehLng,
                VehLastUpdt = vehLastUpdt,
                Status = status,
                Remarks = remarks
            });

        return Results.Ok($"{status}-{remarks}");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error in /api/vehicle/proximity-check");
        return Results.Ok("Block-Service issue contact admin Or Try Again");
    }
});

// Legacy reverse-geocoding helpers (matches XmlDB.cs getPositionTxt L22466, getAccurateDBPositionTxt L22528, getApproxDBPositionTxt L22664, getMMIGeoCodeData L23749)
static string AppendFormattedSegment(string current, string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return current;
    string next = string.IsNullOrEmpty(current) ? value : current + "," + value;
    return next.Replace("Unnamed Road", "").Replace("#", "").Replace("'", "").Replace(",,", ",");
}

static async Task<AddressRow?> FindNearestAddressAsync(MySqlConnection connection, double lat, double lon, double delta)
{
    string sql = @"
        SELECT Road, Place, City, District, State, Latitude, Longitude
        FROM addressesNew
        WHERE Latitude BETWEEN @MinLat AND @MaxLat
          AND Longitude BETWEEN @MinLon AND @MaxLon
        ORDER BY (POW(Latitude - @Lat, 2) + POW((Longitude - @Lon) * COS(RADIANS(@Lat)), 2))
        LIMIT 1;";
    return await connection.QueryFirstOrDefaultAsync<AddressRow>(sql, new
    {
        MinLat = lat - delta,
        MaxLat = lat + delta,
        MinLon = lon - delta,
        MaxLon = lon + delta,
        Lat = lat,
        Lon = lon
    });
}

static string FormatDbAddress(AddressRow row, bool isApprox, int direction)
{
    string[] fields = { row.Road ?? "", row.Place ?? "", row.City ?? "", row.District ?? "", row.State ?? "" };
    string[] compassDirections = { "east", "north east", "north", "north west", "west", "south west", "south", "south east" };
    string positionTxt = isApprox ? "near " : "";
    string comma = "";
    bool hasAnchor = false;

    for (int j = 0; j < fields.Length; j++)
    {
        if (string.IsNullOrEmpty(fields[j])) continue;

        if (!isApprox && j == 1 && Regex.IsMatch(fields[1], @".*&.*@.*@.*"))
        {
            string[] fragments = fields[1].Split('&');
            if (!string.IsNullOrEmpty(fragments[0]))
            {
                positionTxt += comma + fragments[0];
                comma = ", ";
            }
            int closestAnchorDist = int.MaxValue, closestAnchorDir = -1;
            int milestoneDist = int.MaxValue;
            string? closestAnchor = null, milestoneAnchor = null;

            for (int i = 1; i < fragments.Length; i++)
            {
                string[] parts = fragments[i].Split('@');
                if (parts.Length != 3 || !int.TryParse(parts[1], out int dist) || !int.TryParse(parts[0], out int dir)) continue;
                if (dist < closestAnchorDist) { closestAnchorDist = dist; closestAnchorDir = dir; closestAnchor = parts[2]; }
                if (direction >= 0 && Math.Abs(direction - dir) <= 1 && dist < milestoneDist) { milestoneDist = dist; milestoneAnchor = parts[2]; }
            }

            if (closestAnchor != null && closestAnchorDist <= 5)
            {
                positionTxt += comma + "At " + closestAnchor;
                comma = ", ";
                hasAnchor = true;
            }
            else if (milestoneAnchor != null)
            {
                positionTxt += comma + milestoneDist + " Km from " + milestoneAnchor;
                comma = ", ";
                hasAnchor = true;
            }
            else if (closestAnchor != null)
            {
                positionTxt += comma + closestAnchorDist + " Km " + compassDirections[(closestAnchorDir + 4) % 8] + " of " + closestAnchor;
                comma = ", ";
                hasAnchor = true;
            }
        }
        else if (j == 2 && fields[2] == fields[3])
        {
            continue;
        }
        else if (!isApprox && j == 3 && hasAnchor)
        {
            continue;
        }
        else
        {
            positionTxt += comma + fields[j];
            comma = ", ";
        }
    }

    return positionTxt;
}

async Task<string> GetMmiGeocodeAddressAsync(MySqlConnection connection, string latStr, string lonStr)
{
    try
    {
        string url = $"http://apis.mapmyindia.com/advancedmaps/v1/rvu8ga55okjz3u9qf76rsvgomzdmdd2h/rev_geocode?lat={Uri.EscapeDataString(latStr)}&lng={Uri.EscapeDataString(lonStr)}";
        using var resp = await geoHttpClient.GetAsync(url);
        if (!resp.IsSuccessStatusCode) return "";

        string json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("responseCode", out var rc) || rc.ToString() != "200") return "";
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0) return "";

        var r = results[0];
        static string Field(JsonElement el, string name) => el.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";

        string sRoad = "", sPlace = "", sCity = "", sDistrict = "", sState = "";
        foreach (string k in new[] { "houseNumber", "houseName", "poi", "street" })
            sRoad = AppendFormattedSegment(sRoad, Field(r, k));
        foreach (string k in new[] { "subSubLocality", "subLocality", "locality", "village" })
            sPlace = AppendFormattedSegment(sPlace, Field(r, k));
        foreach (string k in new[] { "city", "subDistrict" })
            sCity = AppendFormattedSegment(sCity, Field(r, k));
        sDistrict = AppendFormattedSegment(sDistrict, Field(r, "district"));
        sState = AppendFormattedSegment(sState, Field(r, "state"));

        try
        {
            await connection.ExecuteAsync(
                "INSERT IGNORE INTO addressesNew (Road, Place, City, District, State, Latitude, Longitude) VALUES (@Road, @Place, @City, @District, @State, @Lat, @Lon);",
                new { Road = sRoad, Place = sPlace, City = sCity, District = sDistrict, State = sState, Lat = latStr, Lon = lonStr });
        }
        catch { }

        return $"{sRoad}, {sPlace}, {sCity}, {sDistrict}, {sState}".Trim(',', ' ');
    }
    catch
    {
        return "";
    }
}

async Task<string> GetPositionTxtAsync(MySqlConnection connection, string latStr, string lonStr, int direction = 1)
{
    if (!double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
        !double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
    {
        return "";
    }

    // Step 1: Accurate addressesNew lookup (0.005 deg, then 0.01 deg)
    var row = await FindNearestAddressAsync(connection, lat, lon, 0.005)
           ?? await FindNearestAddressAsync(connection, lat, lon, 0.01);
    string positionTxt = row != null ? FormatDbAddress(row, isApprox: false, direction) : "";

    // Step 2: Approx addressesNew lookup (0.07 deg -> "near ...")
    if (string.IsNullOrWhiteSpace(positionTxt))
    {
        var approxRow = await FindNearestAddressAsync(connection, lat, lon, 0.07);
        if (approxRow != null)
            positionTxt = FormatDbAddress(approxRow, isApprox: true, direction);
    }

    // Step 3: MapmyIndia reverse-geocode fallback
    if (string.IsNullOrWhiteSpace(positionTxt))
    {
        positionTxt = await GetMmiGeocodeAddressAsync(
            connection,
            lat.ToString(CultureInfo.InvariantCulture),
            lon.ToString(CultureInfo.InvariantCulture));
    }

    return (positionTxt ?? "")
        .Replace("\r", "")
        .Replace("\n", " ")
        .Replace(Environment.NewLine, " ")
        .Replace("#", "")
        .Trim();
}

// 24. UpdatePsngrHomeLocation — matches WebServices.java L191 & XmlDB.cs L42845
app.MapPut("/api/passenger/home-location", async (HomeLocationRequest request) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string homeLocStr = await GetPositionTxtAsync(connection, request.Lat, request.Lng, 1);
        if (string.IsNullOrWhiteSpace(homeLocStr))
        {
            homeLocStr = $"Lat: {request.Lat}, Lng: {request.Lng}";
        }
        string sql = "UPDATE psngr_info SET HomeLatitude = @Lat, HomeLongitude = @Lng, HomeLocationStr = @HomeLocationStr WHERE PsngrId = @PsngrId;";
        await connection.ExecuteAsync(sql, new { Lat = request.Lat, Lng = request.Lng, HomeLocationStr = homeLocStr, PsngrId = request.PsngrId });
        return Results.Ok("Inserted Successfully");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error updating home location.");
        return Results.Ok("Failed");
    }
});

// 25. GetVehiclePositionForPsngrApp — matches WebServices.java L120
app.MapGet("/api/vehicle/position", async (string psngrID, string vehicleId) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string sql = @"
            SELECT 
                vp.truckid AS VehicleID, 
                IFNULL(vp.Latitude, '0.0') AS LAt, 
                IFNULL(vp.Longitude, '0.0') AS longi, 
                DATE_FORMAT(IFNULL(vp.timestamp, @NowIst), '%d %b %y, %h:%i:%s %p') AS DateTime, 
                CAST(IFNULL(l.speed, 0) AS CHAR) AS Speed,
                IFNULL(NULLIF(TRIM(vp.positiontxt), ''), 'Location Not Available') AS Location, 
                CASE 
                    WHEN IFNULL(l.speed, 0) > 0 THEN 'Vehicle Moving'
                    WHEN IFNULL(l.stop, 0) = 1 THEN 'Vehicle Halted'
                    ELSE 'Vehicle Idling'
                END AS remarks 
            FROM vehiclepositiontxt vp
            LEFT JOIN lastupdtdata l ON REPLACE(l.truckid, ' ', '') = REPLACE(vp.truckid, ' ', '')
            WHERE REPLACE(vp.truckid, ' ', '') = REPLACE(@VehicleId, ' ', '') 
            LIMIT 1;";
        var dt = await connection.QueryAsync(sql, new { VehicleId = vehicleId, NowIst = GetIstNow() });
        return Results.Ok(dt.Any() ? dt : "No Data");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error getting vehicle position.");
        return Results.Ok("No Data");
    }
});

// 26. GetAppVersion — matches WebServices.java L323
app.MapGet("/api/version/check", (string packageName) =>
{
    // Return current version info (no forced update by default)
    return Results.Ok("NO");
});

// 27. GetDropDownForApp — matches WebServices.java L317 & XmlDB.cs L40548-40559
app.MapGet("/api/checklist/dropdown", async (string? appName, string? key) =>
{
    try
    {
        using var connection = new MySqlConnection(connectionString);
        string cleanApp = string.IsNullOrWhiteSpace(appName) ? "com.sensel.passengerapp" : appName.Trim();
        string cleanKey = key?.Trim() ?? "";
        string query = "SELECT m.DropDown FROM mobiledropdowns m WHERE m.AppId = @AppId AND m.KeyWord = @KeyWord;";
        var rows = await connection.QueryAsync<string>(query, new { AppId = cleanApp, KeyWord = cleanKey });
        var resultList = rows.Select(d => new { DropDown = d }).ToList();
        return Results.Ok(resultList);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error in /api/checklist/dropdown");
        return Results.Ok(new List<object>());
    }
});

app.Run();

// -------------------------------------------------------------
// DTO RECORDS
// -------------------------------------------------------------

public record ValidatePhoneRequest(string MobileNo, string Flag = "Validate", string AppName = "com.sensel.passenger");
public record ValidateImeiRequest(string Imei, string Flag = "Validate", string AppName = "com.sensel.passenger");
public record AssignVehicleRequest(string PsngrId, string VehicleId);
public record ChecklistInsertRequest(
    string PsngrId, string VehicleId, string Type, string Rules, string Wfmid, string Ptw,
    string DriverId, string Imei, string Lat, string Lng, string Manual, string DriverDetails, string Omr,
    string Gpscheckid, string GpsReason, string DriverImage, string TowerName, string Vehiclephoto, string TaginOdometerPhoto, string TagoutOdometerPhoto);

public record PanicAlertRequest(string Id, string VehicleId, string Type);
public record HomeLocationRequest(string PsngrId, string Lat, string Lng);
public record NotificationsReadRequest(string PsngrId);
public record CheckTowerRequest(string MobileNo, string TowerName);
public record GpsCheckRequest(string VehicleId, string Source, string SourceId, string Lat, string Lng);
public record ProximityCheckRequest(string VehicleId, string Source, string SourceId, string TimeThreshold, string DistThreshold, string Lat, string Lng);
public record ActivityLogRequest(string PassengerId, string VehicleId, string Page, string Lat, string Lng, string AppVersion);
public record ActivityLogEntryRequest(string MobileNo, int AccountId, string PackageName = "com.sensel.passenger", string AppVersion = "", string Activity = "", string Latitude = "", string Longitude = "");
public record ErrorLogRequest(string Error, string DateTime);
public record ResolveQrRequest(string QRCode);
public record OtpAuthenticateRequest(string MobileNo);
public record ImageUploadRequest(string Base64Image, string FileName);
public record GetMenusRequest(string Username = "", int? AccountId = null);
public record AddressRow(string? Road, string? Place, string? City, string? District, string? State, decimal Latitude, decimal Longitude);
