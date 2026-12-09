using DB.DBB;
using Digital_Pharma.Models;
using Digital_Pharma.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Security.Claims;
using System.ComponentModel.DataAnnotations;
using System.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace DigitalPharma.MVC.Controllers
{
    [Authorize]
    [AutoValidateAntiforgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class HomeController : Controller
    {
        private readonly OpenFdaService _fdaService;
        private readonly GeminiAiService _claudeService;
        private readonly PharmaDbContext _context;
        private readonly AccountPasswordService _passwords;
        private readonly PasswordResetEmailService _resetEmails;
        private readonly PatientAlertService _patientAlerts;
        private readonly IConfiguration _configuration;
        private readonly ITimeLimitedDataProtector _emailChangeProtector;
        private readonly ITimeLimitedDataProtector _signupProtector;
        private const string SignupCookie = "DigitalPharma.EmailCheck";
        private int? CurrentUserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

        public HomeController(PharmaDbContext context, OpenFdaService fdaService, GeminiAiService claudeService,
            AccountPasswordService passwords, PasswordResetEmailService resetEmails, PatientAlertService patientAlerts, IConfiguration configuration, IDataProtectionProvider protection)
        {
            _context = context;
            _passwords = passwords;
            _fdaService = fdaService;
            _claudeService = claudeService;
            _resetEmails = resetEmails;
            _patientAlerts = patientAlerts;
            _configuration = configuration;
            _signupProtector = protection.CreateProtector("DigitalPharma.EmailCode.v1").ToTimeLimitedDataProtector();
            _emailChangeProtector = protection.CreateProtector("DigitalPharma.AccountEmailChange.v1").ToTimeLimitedDataProtector();
        }

        // ─── Authentication ───────────────────────────────────────────────────
        [HttpGet]
        [AllowAnonymous]
        public IActionResult Auth()
        {
            if (CurrentUserId != null)
                return User.IsInRole(AccountRoles.Admin) ? RedirectToAction("Index","Admin") :
                    User.IsInRole(AccountRoles.Doctor) ? RedirectToAction("Dashboard","Doctor") :
                    User.IsInRole(AccountRoles.Applicant) ? RedirectToAction("Status","Doctor") : RedirectToAction("Index","Health");
            return View();
        }

        private static string NormalizePhoneDigits(string value) =>
            string.Concat(value.Select(c => c switch
            {
                >= '٠' and <= '٩' => (char)('0' + c - '٠'),
                >= '۰' and <= '۹' => (char)('0' + c - '۰'),
                _ => c
            }));

        private static bool IsJordanianMobile(string number) =>
            number.Length == 10 && number.StartsWith("07", StringComparison.Ordinal) && number.All(char.IsAsciiDigit);

        // Registration and login share an IP-based request limit.
        [HttpPost, AllowAnonymous, EnableRateLimiting("accounts")]
        public async Task<IActionResult> SignUp(string? email, string? password,
            string? confirmPassword, string accountType = "patient")
        {
            if (accountType is not ("patient" or "doctor")) return BadRequest();
            email = (email ?? "").Trim().ToLowerInvariant();
            if (email.Length > 254 || !new EmailAddressAttribute().IsValid(email) ||
                password is not { Length: >= 8 and <= 128 } || password != confirmPassword)
            {
                TempData["SignupError"] = "تحقّق من البريد الإلكتروني وتطابق كلمتي المرور. استخدم من 8 إلى 128 حرفًا.";
                return RedirectToAction(nameof(Auth));
            }

            var user = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                if (await _context.Users.AnyAsync(account => account.Email.ToLower() == email)) return null;
                var account = new User
                {
                    UserName = "مستخدم", Email = email, DateOfBirth = new DateTime(1900, 1, 1),
                    RequiresAccountCompletion = true, IsDoctorApplicant = accountType == "doctor"
                };
                account.PasswordHash = _passwords.Hash(account, password);
                _context.Users.Add(account);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return account;
            });
            if (user == null)
            {
                TempData["SignupError"] = "تعذّر إنشاء الحساب بهذه البيانات. جرّب تسجيل الدخول إن كان لديك حساب.";
                return RedirectToAction(nameof(Auth));
            }
            await StartEmailCodeAsync(user, HttpContext.RequestAborted);
            return RedirectToAction(nameof(VerifyEmailNotice));
        }

        [HttpPost, AllowAnonymous, EnableRateLimiting("accounts")]
        public async Task<IActionResult> Login(string email, string password)
        {
            var normalizedEmail = (email ?? "").Trim().ToLowerInvariant();
            var user = normalizedEmail.Length <= 254 && !string.IsNullOrEmpty(password) && password.Length <= 128
                ? await AccountRoles.AuthenticationFields(_context.Users.AsNoTracking().Where(u => u.Email.ToLower() == normalizedEmail)).FirstOrDefaultAsync() : null;
            var verification = user == null ? PasswordVerificationResult.Failed : _passwords.Verify(user, password);
            if (user == null || verification == PasswordVerificationResult.Failed || user.LockoutEnd > DateTimeOffset.UtcNow)
            {
                TempData["LoginEmail"] = normalizedEmail.Length<=254?normalizedEmail:"";
                TempData["LoginError"] = "البريد الإلكتروني أو كلمة المرور غير صحيحة، أو الحساب غير متاح.";
                return RedirectToAction("Auth");
            }
            if(!user.EmailConfirmed)
            {
                user.Email = normalizedEmail;
                var ticket = ReadSignupTicket();
                if (ticket?.UserId != user.Id || ticket.SessionVersion != user.SessionVersion)
                    await StartEmailCodeAsync(user, HttpContext.RequestAborted);
                return RedirectToAction(nameof(VerifyEmailNotice));
            }
            if (verification == PasswordVerificationResult.SuccessRehashNeeded || !string.IsNullOrEmpty(user.Password))
            {
                var hash = verification == PasswordVerificationResult.SuccessRehashNeeded
                    ? _passwords.Hash(user, password) : user.PasswordHash;
                var updated = await _context.Users
                    .Where(u => u.Id == user.Id && u.SessionVersion == user.SessionVersion && u.PasswordHash == user.PasswordHash)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(u => u.PasswordHash, hash)
                        .SetProperty(u => u.Password, string.Empty));
                if (updated == 0)
                {
                    TempData["LoginError"] = "تغيّرت بيانات الحساب. أعد تسجيل الدخول.";
                    return RedirectToAction("Auth");
                }
            }
            await SignInUserAsync(user);
            return await LandingAsync(user);
        }

        [HttpGet, AllowAnonymous]
        public IActionResult ForgotPassword() => View();

        private sealed record SignupTicket(int UserId, int SessionVersion, int? TokenId, string Secret);

        private SignupTicket? ReadSignupTicket()
        {
            if (!Request.Cookies.TryGetValue(SignupCookie, out var value)) return null;
            try { return JsonSerializer.Deserialize<SignupTicket>(_signupProtector.Unprotect(value)); }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { return null; }
        }

        private static byte[] HashEmailCode(string secret, string code) =>
            HMACSHA256.HashData(Convert.FromBase64String(secret), System.Text.Encoding.ASCII.GetBytes(code));

        private async Task StartEmailCodeAsync(User user, CancellationToken cancellationToken)
        {
            var ticket = ReadSignupTicket();
            if (ticket?.UserId != user.Id || ticket.SessionVersion != user.SessionVersion)
                ticket = new SignupTicket(user.Id, user.SessionVersion, null, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var code = RandomNumberGenerator.GetInt32(1000000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var hash = HashEmailCode(secret, code);
            var entry = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var now = DateTimeOffset.UtcNow;
                if (await _context.EmailConfirmationTokens.AnyAsync(item =>
                    item.UserId == user.Id && item.CreatedAt > now.AddMinutes(-1), cancellationToken))
                    return null;
                var pending = _context.EmailConfirmationTokens.Where(item => item.UserId == user.Id && item.UsedAt == null);
                await pending.ExecuteUpdateAsync(update => update.SetProperty(item => item.UsedAt, (DateTimeOffset?)now), cancellationToken);
                var token = new EmailConfirmationToken { UserId = user.Id, TokenHash = hash, CreatedAt = now, ExpiresAt = now.AddMinutes(10) };
                _context.EmailConfirmationTokens.Add(token);
                await _context.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return token;
            });
            if (entry != null)
            {
                ticket = ticket with { TokenId = entry.Id, Secret = secret };
                if (!await _resetEmails.SendEmailCodeAsync(user.Email, code, cancellationToken))
                    TempData["CodeError"] = "تعذّر إرسال الرمز. جرّب إعادة الإرسال بعد دقيقة.";
            }
            else
                TempData["CodeError"] = "يمكنك طلب رمز جديد بعد دقيقة من آخر إرسال.";

            Response.Cookies.Append(SignupCookie, _signupProtector.Protect(JsonSerializer.Serialize(ticket), TimeSpan.FromHours(1)),
                new CookieOptions { HttpOnly = true, Secure = Request.IsHttps, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromHours(1) });
        }

        [HttpGet, AllowAnonymous]
        public async Task<IActionResult> VerifyEmailNotice()
        {
            var ticket = ReadSignupTicket();
            if (ticket == null) return RedirectToAction(nameof(Auth));
            var email = await _context.Users.Where(u => u.Id == ticket.UserId && !u.EmailConfirmed && u.SessionVersion == ticket.SessionVersion)
                .Select(u => u.Email).SingleOrDefaultAsync();
            if (email == null) return RedirectToAction(nameof(Auth));
            ViewData["AuthStep"] = "verify";
            ViewData["VerificationEmail"] = email;
            return View("Auth");
        }

        [HttpPost, AllowAnonymous, EnableRateLimiting("emailCode")]
        public async Task<IActionResult> VerifyEmailCode(string? code, CancellationToken cancellationToken)
        {
            var ticket = ReadSignupTicket();
            if (ticket == null) return RedirectToAction(nameof(Auth));
            code = NormalizePhoneDigits(code?.Trim() ?? "");
            if (ticket.TokenId is not int tokenId || code.Length != 6 || !code.All(char.IsAsciiDigit))
            {
                TempData["CodeError"] = "أدخل رمز التحقق المكوّن من ستة أرقام.";
                return RedirectToAction(nameof(VerifyEmailNotice));
            }

            var hash = HashEmailCode(ticket.Secret, code);
            var confirmed = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var entry = await _context.EmailConfirmationTokens.Include(t => t.User).SingleOrDefaultAsync(t =>
                    t.Id == tokenId && t.UserId == ticket.UserId && !t.User.EmailConfirmed &&
                    t.User.SessionVersion == ticket.SessionVersion && t.UsedAt == null && t.ExpiresAt > DateTimeOffset.UtcNow &&
                    t.CodeAttempts < 5 && (t.User.LockoutEnd == null || t.User.LockoutEnd <= DateTimeOffset.UtcNow), cancellationToken);
                if (entry == null) return false;
                entry.CodeAttempts++;
                var matches = CryptographicOperations.FixedTimeEquals(hash, entry.TokenHash);
                if (matches)
                {
                    entry.UsedAt = DateTimeOffset.UtcNow;
                    entry.User.EmailConfirmed = true;
                    entry.User.SessionVersion++;
                }
                await _context.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return matches;
            });
            if (!confirmed)
            {
                TempData["CodeError"] = "الرمز غير صحيح أو لم يعد صالحًا. تحقّق منه أو اطلب رمزًا جديدًا.";
                return RedirectToAction(nameof(VerifyEmailNotice));
            }

            Response.Cookies.Delete(SignupCookie);
            var user = await AccountRoles.AuthenticationFields(_context.Users.AsNoTracking().Where(u => u.Id == ticket.UserId))
                .SingleAsync(cancellationToken);
            await SignInUserAsync(user);
            return await LandingAsync(user);
        }

        [HttpGet,AllowAnonymous]
        public async Task<IActionResult> ConfirmEmail(string? token,CancellationToken cancellationToken)
        {
            if(!TryHashResetToken(token,out var hash))return View("ResetPasswordInvalid");
            var confirmedUserId = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                var now = DateTimeOffset.UtcNow;
                var validTokens = _context.EmailConfirmationTokens
                    .Where(t => t.TokenHash == hash && t.UsedAt == null && t.ExpiresAt > now && !t.User.EmailConfirmed);
                var userId = await validTokens.Select(t => (int?)t.UserId).SingleOrDefaultAsync(cancellationToken);
                if (userId == null || await validTokens.ExecuteUpdateAsync(
                    setters => setters.SetProperty(t => t.UsedAt, now), cancellationToken) != 1)
                    return null;

                await _context.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(setters => setters
                    .SetProperty(u => u.EmailConfirmed, true)
                    .SetProperty(u => u.SessionVersion, u => u.SessionVersion + 1), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return userId;
            });
            if (confirmedUserId == null) return View("ResetPasswordInvalid");
            var user = await AccountRoles.AuthenticationFields(_context.Users.AsNoTracking()
                .Where(u => u.Id == confirmedUserId)).SingleAsync(cancellationToken);
            await SignInUserAsync(user);
            TempData["Success"]="تم تأكيد البريد الإلكتروني.";
            return await LandingAsync(user);
        }

        [HttpPost, AllowAnonymous, EnableRateLimiting("emailCode")]
        public async Task<IActionResult> ResendEmailConfirmation(CancellationToken cancellationToken)
        {
            var ticket = ReadSignupTicket();
            if (ticket == null) return RedirectToAction(nameof(Auth));
            var now = DateTimeOffset.UtcNow;
            var user = await _context.Users.AsNoTracking().SingleOrDefaultAsync(u =>
                u.Id == ticket.UserId && !u.EmailConfirmed && u.SessionVersion == ticket.SessionVersion &&
                (u.LockoutEnd == null || u.LockoutEnd <= now), cancellationToken);
            if (user == null) return RedirectToAction(nameof(Auth));
            await StartEmailCodeAsync(user, cancellationToken);
            return RedirectToAction(nameof(VerifyEmailNotice));
        }

        [HttpPost, AllowAnonymous, EnableRateLimiting("passwordRecovery")]
        public async Task<IActionResult> ForgotPassword(string email, CancellationToken cancellationToken)
        {
            var normalizedEmail = (email ?? "").Trim().ToLowerInvariant();
            if (normalizedEmail.Length <= 254 && new EmailAddressAttribute().IsValid(normalizedEmail))
            {
                var encodedToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var resetUrl = BuildPublicUrl(nameof(ResetPassword), new { token = encodedToken });
                if (resetUrl != null && TryHashResetToken(encodedToken, out var hash))
                {
                    var token = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                    {
                        _context.ChangeTracker.Clear();
                        await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                        var user = await _context.Users.SingleOrDefaultAsync(u => u.Email.ToLower() == normalizedEmail, cancellationToken);
                        var now = DateTimeOffset.UtcNow;
                        if (user == null || user.LockoutEnd > now) return null;

                        var reset = new PasswordResetToken
                        {
                            UserId = user.Id, TokenHash = hash, CreatedAt = now,
                            ExpiresAt = now.AddMinutes(30)
                        };
                        _context.PasswordResetTokens.Add(reset);
                        await _context.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return reset;
                    });

                    if (token != null && !await _resetEmails.SendAsync(normalizedEmail, resetUrl, cancellationToken))
                    {
                        _context.PasswordResetTokens.Remove(token);
                        await _context.SaveChangesAsync(cancellationToken);
                    }
                }
            }
            return RedirectToAction(nameof(ForgotPasswordConfirmation));
        }

        [HttpGet, AllowAnonymous]
        public IActionResult ForgotPasswordConfirmation() => View();

        [HttpGet, AllowAnonymous]
        public async Task<IActionResult> ResetPassword(string? token, CancellationToken cancellationToken)
        {
            if (!TryHashResetToken(token, out var hash))
                return View("ResetPasswordInvalid");
            var email = await ActiveResetToken(hash).Select(t => t.User.Email).SingleOrDefaultAsync(cancellationToken);
            if (email == null) return View("ResetPasswordInvalid");
            ViewBag.Token = token;
            ViewBag.ResetEmail = email;
            return View();
        }

        [HttpPost, AllowAnonymous, EnableRateLimiting("passwordRecovery")]
        public async Task<IActionResult> ResetPassword(string token, string password, string confirmPassword, CancellationToken cancellationToken)
        {
            if (!TryHashResetToken(token, out var hash)) return View("ResetPasswordInvalid");
            if (string.IsNullOrEmpty(password) || password.Length is < 8 or > 128 || password != confirmPassword)
            {
                var email = await ActiveResetToken(hash).Select(t => t.User.Email).SingleOrDefaultAsync(cancellationToken);
                if (email == null) return View("ResetPasswordInvalid");
                ViewBag.Token = token;
                ViewBag.ResetEmail = email;
                ViewBag.Error = string.IsNullOrEmpty(password) || password.Length is < 8 or > 128
                    ? "اكتب كلمة مرور بين 8 و128 حرفًا."
                    : "كلمتا المرور غير متطابقتين. اكتبهما مرة أخرى.";
                return View();
            }

            var reset = await ActiveResetToken(hash).Include(t => t.User).SingleOrDefaultAsync(cancellationToken);
            if (reset == null) return View("ResetPasswordInvalid");
            var now = DateTimeOffset.UtcNow;
            reset.User.PasswordHash = _passwords.Hash(reset.User, password);
            reset.User.Password = string.Empty;
            reset.User.SessionVersion++;
            var activeTokens = await _context.PasswordResetTokens.Where(t => t.UserId == reset.UserId && t.UsedAt == null).ToListAsync(cancellationToken);
            foreach (var item in activeTokens) item.UsedAt = now;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["LoginEmail"] = reset.User.Email;
            TempData["RecoverySuccess"] = "تم تعيين كلمة المرور الجديدة. يمكنك تسجيل الدخول الآن.";
            return RedirectToAction(nameof(Auth));
        }

        private IQueryable<PasswordResetToken> ActiveResetToken(byte[] hash) =>
            _context.PasswordResetTokens.Where(t => t.TokenHash.SequenceEqual(hash) && t.UsedAt == null && t.ExpiresAt > DateTimeOffset.UtcNow);

        private string? BuildPublicUrl(string action,object values)
        {
            var configuredBase=_configuration["App:PublicBaseUrl"]?.TrimEnd('/');
            var relative=Url.Action(action,"Home",values);
            return Uri.TryCreate(configuredBase,UriKind.Absolute,out var baseUri)&&relative!=null?new Uri(baseUri,relative).AbsoluteUri:null;
        }

        private static bool TryHashResetToken(string? token, out byte[] hash)
        {
            hash = [];
            if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return false;
            try
            {
                var bytes = WebEncoders.Base64UrlDecode(token);
                if (bytes.Length != 32) return false;
                hash = SHA256.HashData(bytes);
                return true;
            }
            catch (FormatException) { return false; }
        }

        [HttpPost]
        public async Task<IActionResult> Logout()
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToAction("Auth");
        }

        private async Task SignInUserAsync(User user) =>
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                await AccountRoles.PrincipalAsync(user, _context), new AuthenticationProperties { IsPersistent = false });

        private async Task<IActionResult> LandingAsync(User user)
        {
            if (user.RequiresAccountCompletion) return RedirectToAction(nameof(CompleteAccount));
            var principal=await AccountRoles.PrincipalAsync(user,_context);
            if(principal.IsInRole(AccountRoles.Admin)) return RedirectToAction("Index","Admin");
            if(principal.IsInRole(AccountRoles.Doctor)) return RedirectToAction("Dashboard","Doctor");
            if(principal.IsInRole(AccountRoles.Applicant))
                return await _context.Doctors.AsNoTracking().AnyAsync(d=>d.UserId==user.Id)
                    ? RedirectToAction("Status","Doctor")
                    : RedirectToAction("Apply","Doctor");
            return RedirectToAction("Index","Health");
        }
        public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var action=context.ActionDescriptor.RouteValues["action"];
            var publicOrAccountActions=new[] { "Auth", "Login", "SignUp", "VerifyEmailNotice", "VerifyEmailCode", "ResendEmailConfirmation", "CompleteAccount", "Logout", "ForgotPassword", "ForgotPasswordConfirmation", "ResetPassword", "ViewShared", "DoctorInfo", "Error" };
            if(User.Identity?.IsAuthenticated==true && !User.IsInRole(AccountRoles.Patient) && !publicOrAccountActions.Contains(action))
            {
                var account=await AccountRoles.AuthenticationFields(_context.Users.AsNoTracking().Where(u=>u.Id==CurrentUserId)).SingleAsync();
                context.Result=await LandingAsync(account); return;
            }
            await next();
        }

        [HttpGet]
        public async Task<IActionResult> CompleteAccount()
        {
            if (CurrentUserId is not int userId) return RedirectToAction(nameof(Auth));
            var user = await _context.Users.SingleAsync(u => u.Id == userId);
            if (!user.RequiresAccountCompletion) return await LandingAsync(user);
            ViewData["AuthStep"] = "complete";
            return View("Auth");
        }

        [HttpPost]
        public async Task<IActionResult> CompleteAccount(string? userName, string? phoneNumber, string? phoneCountryCode,
            DateTime dateOfBirth, string? gender, bool acceptsMedicationResponsibility)
        {
            if (CurrentUserId is not int userId) return RedirectToAction(nameof(Auth));
            var user = await _context.Users.SingleAsync(u => u.Id == userId);
            if (!user.RequiresAccountCompletion) return await LandingAsync(user);
            userName = userName?.Trim();
            var country = NormalizePhoneDigits(phoneCountryCode?.Trim() ?? "962");
            var phone = NormalizePhoneDigits(phoneNumber?.Trim() ?? "");
            var today = DoseSchedule.Now.Date;
            if (!ModelState.IsValid || userName is not { Length: >= 2 and <= 100 } ||
                country.Length is < 1 or > 3 || country[0] == '0' || !country.All(char.IsAsciiDigit) ||
                phone.Length == 0 || phone.Length + country.Length > 15 || !phone.All(char.IsAsciiDigit) ||
                (country == "962" && !IsJordanianMobile(phone)) ||
                dateOfBirth < today.AddYears(-120) || dateOfBirth > today ||
                gender is not ("male" or "female") || !acceptsMedicationResponsibility)
            {
                TempData["CompletionError"] = "أكمل جميع الحقول وحدّد مربع التعهّد. للرقم الأردني، اكتب 10 أرقام تبدأ بـ 07.";
                ViewData["AuthStep"] = "complete";
                return View("Auth");
            }

            user.UserName = userName;
            user.PhoneNumber = "+" + country + (country == "962" ? phone[1..] : phone);
            user.DateOfBirth = dateOfBirth.Date;
            user.Gender = gender;
            user.RequiresAccountCompletion = false;
            user.ProfileCompleted = true;
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                TempData["CompletionError"] = "تغيّرت بيانات الحساب. حاول مرة أخرى.";
                return RedirectToAction(nameof(CompleteAccount));
            }
            await SignInUserAsync(user);
            return await LandingAsync(user);
        }

        [HttpGet]
        public IActionResult ProfileSetup() => RedirectToAction("Index","Health");
        [HttpPost]
        public IActionResult ProfileSetup(string? unused) => RedirectToAction("Index","Health");

        // ─── Main Drug Checker ─────────────────────────────────────────────────
        [HttpGet]
        public IActionResult Index()
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");
            return View();
        }

        [HttpPost]
        public async Task<IActionResult> CheckInteraction(string drugName1, string drugName2)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            drugName1=(drugName1??"").Trim();drugName2=(drugName2??"").Trim();
            if (drugName1.Length is < 2 or > 100 || drugName2.Length is < 2 or > 100 ||
                string.Equals(drugName1,drugName2,StringComparison.OrdinalIgnoreCase))
            {
                ViewBag.Error = "أدخل اسمين مختلفين، من حرفين إلى 100 حرف لكل دواء.";
                return View("Index");
            }

            var (user, savedMeds, clinicalContext) = await LoadClinicalInputsAsync(userId.Value);

            var task1 = _fdaService.GetDrugDataAsync(drugName1);
            var task2 = _fdaService.GetDrugDataAsync(drugName2);
            await Task.WhenAll(task1, task2);

            var res1 = await task1;
            var res2 = await task2;

            OpenFdaResult? drug1 = res1?.Results?.FirstOrDefault();
            OpenFdaResult? drug2 = res2?.Results?.FirstOrDefault();

            string? fdaInfo1 = drug1?.DrugInteractions != null
                ? string.Join(" ", drug1.DrugInteractions) : null;
            string? fdaInfo2 = drug2?.DrugInteractions != null
                ? string.Join(" ", drug2.DrugInteractions) : null;

            string displayName1 = drug1?.OpenFda?.BrandName?.FirstOrDefault()
                ?? drug1?.OpenFda?.GenericName?.FirstOrDefault()
                ?? drugName1;
            string displayName2 = drug2?.OpenFda?.BrandName?.FirstOrDefault()
                ?? drug2?.OpenFda?.GenericName?.FirstOrDefault()
                ?? drugName2;

            var aiResult = await _claudeService.AnalyzeDrugInteractionAsync(
                displayName1, displayName2,
                user?.Gender, user?.Age,
                clinicalContext, user?.IsPregnant,
                fdaInfo1, fdaInfo2,
                savedMeds.Count > 0 ? savedMeds : null);
            var evidence=WithClinicalAvailability(InteractionEvidence.Assess(aiResult,drug1,drug2));
            var evaluatedAt=DateTimeOffset.UtcNow;
            var summary=string.IsNullOrWhiteSpace(aiResult.Summary)?evidence.Note:aiResult.Summary;

            var patientContext = BuildPatientSnapshot(user)+" | "+clinicalContext;

            var search = new Search
            {
                Drug1Name      = displayName1,
                Drug2Name      = displayName2,
                InteractionFound = evidence.Severity!="unknown" && aiResult.InteractionFound,
                ResultMessage  = summary,
                AiAnalysis     = aiResult.Details,
                Severity       = evidence.Severity,
                Recommendation = aiResult.Recommendation,
                PatientContext = patientContext,
                SafeAlternatives = aiResult.SafeAlternatives,
                UserId         = userId,
                CheckGroupId   = Guid.NewGuid(),
                CheckKind      = "pair",
                EvidenceStatus = evidence.Status,
                EvidenceNote   = evidence.Note,
                SourceSummary  = SourceSummary(evidence.Status),
                EvaluatedAt    = evaluatedAt
            };

            int? savedSearchId = null;
            try
            {
                _context.Searches.Add(search);
                await _context.SaveChangesAsync();
                savedSearchId = search.Id;
            }
            catch { /* don't fail the whole request if save fails */ }

            var viewModel = new InteractionAnalysis
            {
                Drug1               = drug1 ?? new OpenFdaResult(),
                Drug2               = drug2 ?? new OpenFdaResult(),
                InteractionFound    = evidence.Severity!="unknown" && aiResult.InteractionFound,
                AnalysisMessage     = summary,
                Severity            = evidence.Severity,
                AiDetails           = aiResult.Details,
                AiRecommendation    = aiResult.Recommendation,
                AiPatientNotes      = aiResult.PatientSpecificNotes,
                AiSafeAlternatives  = aiResult.SafeAlternatives,
                AiSavedMedConflicts = aiResult.SavedMedConflicts,
                DisplayDrug1        = displayName1,
                DisplayDrug2        = displayName2,
                AiSuccess           = aiResult.Success,
                EvaluationStatus    = evidence.Status,
                EvidenceNote        = evidence.Note,
                EvaluatedAt         = evaluatedAt,
                SearchId            = savedSearchId
            };

            return View("Result", viewModel);
        }

        // ─── Multi-Drug Interaction Checker ────────────────────────────────────
        [HttpPost]
        public async Task<IActionResult> CheckMultiInteraction(List<string> drugNames)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            var drugs = (drugNames??[]).Select(d=>(d??"").Trim()).Where(d=>d.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (drugs.Count < 2 || drugs.Count>6 || drugs.Any(d=>d.Length is <2 or >100))
            {
                TempData["Error"] = "أدخل من دوائين إلى 6 أدوية مختلفة، وبحد أقصى 100 حرف للاسم.";
                return RedirectToAction("Index");
            }

            var (user, savedMeds, clinicalContext) = await LoadClinicalInputsAsync(userId.Value);
            var vm = new MultiDrugCheckViewModel { DrugNames = drugs };
            var lookups=await Task.WhenAll(drugs.Select(async d=>(Name:d,Result:(await _fdaService.GetDrugDataAsync(d))?.Results?.FirstOrDefault())));
            var labels=lookups.ToDictionary(x=>x.Name,x=>x.Result,StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < drugs.Count; i++)
            {
                for (int j = i + 1; j < drugs.Count; j++)
                {
                    var d1 = drugs[i];
                    var d2 = drugs[j];

                    var r1=labels[d1];var r2=labels[d2];

                    string dn1 = r1?.OpenFda?.BrandName?.FirstOrDefault() ?? r1?.OpenFda?.GenericName?.FirstOrDefault() ?? d1;
                    string dn2 = r2?.OpenFda?.BrandName?.FirstOrDefault() ?? r2?.OpenFda?.GenericName?.FirstOrDefault() ?? d2;

                    string? fi1 = r1?.DrugInteractions != null ? string.Join(" ", r1.DrugInteractions) : null;
                    string? fi2 = r2?.DrugInteractions != null ? string.Join(" ", r2.DrugInteractions) : null;

                    var ai = await _claudeService.AnalyzeDrugInteractionAsync(
                        dn1, dn2,
                        user?.Gender, user?.Age,
                        clinicalContext, user?.IsPregnant,
                        fi1, fi2,savedMeds.Count>0?savedMeds:null);
                    var evidence=WithClinicalAvailability(InteractionEvidence.Assess(ai,r1,r2));

                    vm.Results.Add(new DrugPairResult
                    {
                        Drug1           = dn1,
                        Drug2           = dn2,
                        Severity        = evidence.Severity,
                        Summary         = string.IsNullOrWhiteSpace(ai.Summary)?evidence.Note:ai.Summary,
                        Details         = ai.Details,
                        Recommendation  = ai.Recommendation,
                        SafeAlternatives = ai.SafeAlternatives,
                        InteractionFound = evidence.Severity!="unknown" && ai.InteractionFound,
                        EvaluationStatus=evidence.Status,EvidenceNote=evidence.Note,EvaluatedAt=DateTimeOffset.UtcNow
                    });
                }
            }

            vm.OverallSeverity=InteractionSeverity.Overall(vm.Results.Select(r=>r.Severity));

            var groupId=Guid.NewGuid();var patientSnapshot=BuildPatientSnapshot(user)+" | "+clinicalContext;
            try
            {
                foreach(var result in vm.Results)
                    _context.Searches.Add(new Search {
                        Drug1Name=result.Drug1,Drug2Name=result.Drug2,InteractionFound=result.InteractionFound,
                        ResultMessage=result.Summary,AiAnalysis=result.Details,Severity=result.Severity,
                        Recommendation=result.Recommendation,SafeAlternatives=result.SafeAlternatives,
                        PatientContext=patientSnapshot,UserId=userId,CheckGroupId=groupId,CheckKind="multi",
                        EvidenceStatus=result.EvaluationStatus,EvidenceNote=result.EvidenceNote,
                        SourceSummary=SourceSummary(result.EvaluationStatus),EvaluatedAt=result.EvaluatedAt,
                        SearchDate=result.EvaluatedAt.LocalDateTime
                    });
                await _context.SaveChangesAsync();
            }
            catch(DbUpdateException)
            {
                _context.ChangeTracker.Clear();
                TempData["HistoryWarning"]="ظهرت النتيجة، لكن تعذر حفظها في السجل.";
            }

            return View("MultiResult", vm);
        }

        // ─── Drug Info Page ────────────────────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> DrugInfo(string? name, bool history = false, int? inquiryId = null, int page = 1)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            var inquiries = _context.DrugInquiries.AsNoTracking().Where(inquiry => inquiry.UserId == userId.Value);
            if (history)
            {
                const int pageSize = 24;
                page = Math.Clamp(page, 1, 10000);
                var entries = await inquiries.OrderByDescending(inquiry => inquiry.Id)
                    .Skip((page - 1) * pageSize)
                    .Select(inquiry => new DrugInquiry { Id = inquiry.Id, DrugName = inquiry.DrugName, CreatedAt = inquiry.CreatedAt })
                    .Take(pageSize + 1).ToListAsync(HttpContext.RequestAborted);
                ViewData["DrugInquiries"] = entries.Take(pageSize).ToList();
                ViewData["DrugInquiryPage"] = page;
                ViewData["DrugInquiryHasMore"] = entries.Count > pageSize;
                return View(new DrugInfoResult { Success = false });
            }
            if (inquiryId.HasValue)
            {
                var snapshot = await inquiries.Where(inquiry => inquiry.Id == inquiryId.Value)
                    .Select(inquiry => inquiry.ResultJson).SingleOrDefaultAsync(HttpContext.RequestAborted);
                if (snapshot == null) return NotFound();
                ViewData["ViewingDrugInquiry"] = true;
                var storedResult = JsonSerializer.Deserialize<DrugInfoResult>(snapshot);
                ViewData["ClinicalDataUnavailable"] = storedResult?.ClinicalDataUnavailable == true;
                return View(storedResult);
            }

            if (string.IsNullOrWhiteSpace(name))
                return View(new DrugInfoResult { QueryName = "", Success = false, ErrorMessage = "يرجى إدخال اسم دواء" });

            name = name.Trim();
            if (name.Length is < 2 or > 100)
                return View(new DrugInfoResult { QueryName = name, Success = false, ErrorMessage = "يجب أن يكون اسم الدواء بين حرفين و100 حرف." });

            var (user, savedMeds, clinicalContext) = await LoadClinicalInputsAsync(userId.Value);
            var aiTask = _claudeService.GetDrugInfoAsync(name, clinicalContext + " | " + BuildPatientSnapshot(user), savedMeds);
            var fdaTask = _fdaService.GetDrugDataAsync(name);
            await Task.WhenAll(aiTask, fdaTask);
            var jsonText = await aiTask;
            var fdaResult = (await fdaTask)?.Results?.FirstOrDefault();
            var fdaInteractions = fdaResult?.DrugInteractions?
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

            var result = new DrugInfoResult
            {
                QueryName = name,
                FdaAvailable = fdaResult != null,
                FdaInteractions = fdaInteractions,
                EvaluatedAt = DateTimeOffset.UtcNow
            };
            try
            {
                var jsonStr = ExtractJsonBrace(jsonText);
                using var doc = JsonDocument.Parse(jsonStr);
                var r = doc.RootElement;

                // Check for error returned by the service
                if (r.TryGetProperty("__error", out var errProp))
                {
                    result.ErrorMessage = errProp.GetString() ?? "تعذر الحصول على التحليل المساعد.";
                }
                else
                {
                result.Name               = GetStr(r, "name",              name);
                result.Category           = GetStr(r, "category",          "");
                result.Purpose            = GetStr(r, "purpose",           "");
                result.Mechanism          = GetStr(r, "mechanism",         "");
                result.SideEffects        = GetStr(r, "sideEffects",       "");
                result.Contraindications  = GetStr(r, "contraindications", "");
                result.PregnancySafety    = GetStr(r, "pregnancySafety",   "");
                result.KeyInteractions    = GetStr(r, "keyInteractions",   "");
                if (string.IsNullOrWhiteSpace(result.KeyInteractions))
                    result.KeyInteractions = GetStr(r, "keyInterinteractions", "");
                result.SavedMedConflicts  = GetStr(r, "savedMedConflicts", "");
                result.ConditionWarnings  = GetStr(r, "conditionWarnings", "");
                result.DosageNotes        = GetStr(r, "dosageNotes",       "");

                // If all main content fields are empty → API call silently failed
                bool isEmpty = string.IsNullOrEmpty(result.Purpose) &&
                               string.IsNullOrEmpty(result.Mechanism) &&
                               string.IsNullOrEmpty(result.SideEffects);
                result.AiAvailable = !isEmpty;
                }
            }
            catch (JsonException)
            {
                result.ErrorMessage = "وصلت استجابة تحليلية غير مكتملة؛ عُرضت البيانات المرجعية المتاحة فقط.";
            }

            result.Success = result.AiAvailable || result.FdaAvailable;
            result.EvidenceStatus = result.AiAvailable && result.FdaAvailable ? "complete"
                : result.Success ? "partial" : "unavailable";
            result.SourceSummary = result.EvidenceStatus switch
            {
                "complete" => "تحليل مساعد مع نشرة دوائية مرجعية",
                "partial" when result.FdaAvailable => "نشرة دوائية مرجعية فقط؛ التحليل المساعد غير متاح",
                "partial" => "تحليل مساعد فقط؛ لم تُوجد نشرة مرجعية مطابقة",
                _ => "لم يتوفر أي مصدر الآن"
            };
            result.EvidenceNote = result.EvidenceStatus switch
            {
                "complete" when string.IsNullOrWhiteSpace(result.FdaInteractions) => "عُثر على النشرة، لكن قسم التداخلات فيها غير متوفر أو غير منظم؛ لا يعني ذلك أن الدواء آمن.",
                "complete" => "تتوفر نتيجة من المصدرين، لكن يجب مراجعة الطبيب أو الصيدلاني قبل تغيير العلاج.",
                "partial" => "المعلومات جزئية ولا تكفي للحكم على الأمان أو نفي التداخلات.",
                _ => "تعذر التحقق حالياً؛ لا تستخدم غياب النتيجة لاتخاذ قرار علاجي."
            };
            if (ViewData["ClinicalDataUnavailable"] is true)
            {
                result.ClinicalDataUnavailable = true;
                result.SavedMedConflicts = string.Empty;
                result.ConditionWarnings = string.Empty;
                if (result.EvidenceStatus == "complete") result.EvidenceStatus = "partial";
                result.EvidenceNote = ClinicalUnavailableNotice + " " + result.EvidenceNote;
            }
            else if (ViewData["UnlinkedMedications"] is true)
            {
                if (result.EvidenceStatus == "complete") result.EvidenceStatus = "partial";
                result.EvidenceNote = UnlinkedMedicationsNotice + " " + result.EvidenceNote;
            }
            if (!result.Success)
                result.ErrorMessage = "تعذر الحصول على معلومات موثوقة حالياً. حاول لاحقاً أو استشر صيدلانياً.";

            _context.DrugInquiries.Add(new DrugInquiry
            {
                UserId = userId.Value,
                DrugName = name,
                CreatedAt = result.EvaluatedAt,
                ResultJson = JsonSerializer.Serialize(result)
            });
            await _context.SaveChangesAsync(HttpContext.RequestAborted);
            return View(result);
        }

        // ─── Drug Autocomplete (AJAX) ──────────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> DrugSuggest(string? q, CancellationToken cancellationToken)
        {
            if (q?.Trim() is not { Length: >= 2 and <= 100 } term)
                return Json(new List<string>());

            var suggestions = await _fdaService.GetDrugSuggestionsAsync(term, cancellationToken);
            return Json(suggestions);
        }

        // ─── Pregnancy Dangerous Drugs ─────────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> PregnancyDrugs()
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var jsonText = await _claudeService.GetPregnancyDangerousDrugsAsync(timeout.Token);

            var drugs = new List<PregnancyDrugItem>();
            try
            {
                var jsonStr = ExtractJsonArray(jsonText);
                using var doc = JsonDocument.Parse(jsonStr);
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    drugs.Add(new PregnancyDrugItem
                    {
                        Name        = GetStr(el, "name",        ""),
                        Category    = GetStr(el, "category",    ""),
                        Risk        = GetStr(el, "risk",        ""),
                        Alternative = GetStr(el, "alternative", ""),
                        Severity    = GetStr(el, "severity",    "serious"),
                    });
                }
            }
            catch (JsonException) { drugs.Clear(); }
            drugs = drugs.Where(d => !string.IsNullOrWhiteSpace(d.Name) && !string.IsNullOrWhiteSpace(d.Risk)).ToList();
            foreach (var drug in drugs)
                if (drug.Severity is not ("critical" or "serious" or "moderate")) drug.Severity = "serious";

            return View(drugs);
        }

        // ─── My Medications (saved list) ───────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> MyMedications()
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            var meds = await _context.UserMedications
                .Where(m => m.UserId == userId)
                .OrderByDescending(m => m.CreatedAt)
                .ToListAsync();

            var today = DoseSchedule.Now.Date;
            var since = today.AddDays(-6);
            var recent = await _context.DoseRecords.AsNoTracking()
                .Where(d => d.UserId == userId && d.Day >= since && d.Day <= today &&
                    (d.Status == "taken" || d.Status == "skipped"))
                .Select(d => d.Status)
                .ToListAsync();
            var taken = recent.Count(status => status == "taken");
            var skipped = recent.Count - taken;

            ViewBag.HealthReview = (await HttpContext.RequestServices.GetRequiredService<HealthPageService>().LoadAsync(userId.Value)).Review;
            return View(new MedicationDashboard
            {
                Medications = meds,
                TakenLast7Days = taken,
                SkippedLast7Days = skipped,
                RecordedAdherencePercent = taken + skipped == 0 ? null : decimal.Round(taken * 100m / (taken + skipped), 0)
            });
        }

        [HttpPost]
        public async Task<IActionResult> AddMedication(string drugName, string? notes)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            if (string.IsNullOrWhiteSpace(drugName) || drugName.Length > 200 || (notes?.Length ?? 0)>1000)
            {
                TempData["MedError"] = "يرجى إدخال اسم الدواء";
                return RedirectToAction("MyMedications");
            }

            var exists = await _context.UserMedications
                .AnyAsync(m => m.UserId == userId && m.DrugName.ToLower() == drugName.Trim().ToLower());
            if (exists)
            {
                TempData["MedError"] = "هذا الدواء موجود بالفعل في قائمتك";
                return RedirectToAction("MyMedications");
            }

            _context.UserMedications.Add(new UserMedication
            {
                DrugName = drugName.Trim(),
                Notes    = notes?.Trim(),
                UserId   = userId.Value
            });
            await _context.SaveChangesAsync();

            TempData["MedSuccess"] = $"تم إضافة \"{drugName.Trim()}\" إلى قائمتك";
            return RedirectToAction("MyMedications");
        }

        [HttpPost]
        public async Task<IActionResult> DeleteMedication(int id)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            var med = await _context.UserMedications
                .FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId);
            if (med != null)
            {
                _context.UserMedications.Remove(med);
                await _context.SaveChangesAsync();
                TempData["MedSuccess"] = $"تم حذف \"{med.DrugName}\"";
            }

            return RedirectToAction("MyMedications");
        }

        [HttpGet]
        public async Task<IActionResult> GetMedicationsJson()
        {
            var userId = CurrentUserId;
            if (userId == null) return Json(new List<object>());

            var meds = await _context.UserMedications
                .Where(m => m.UserId == userId && !m.IsStopped)
                .Select(m => new { m.Id, m.DrugName, m.Notes })
                .ToListAsync();

            return Json(meds);
        }

        // ─── AI Follow-up Chat (AJAX) ──────────────────────────────────────────
        [HttpPost]
        public async Task<IActionResult> AiChat(string question, string context)
        {
            var userId = CurrentUserId;
            if (userId == null) return Json(new { success = false, answer = "غير مصرح" });

            if (string.IsNullOrWhiteSpace(question))
                return Json(new { success = false, answer = "يرجى كتابة سؤالك" });

            var answer = await _claudeService.AskFollowUpAsync(question, context ?? "");
            return Json(new { success = true, answer });
        }

        [HttpPost, Authorize(Roles = "Patient"), EnableRateLimiting("aiChat")]
        public async Task<IActionResult> AssistantChat([FromBody] AssistantChatRequest request)
        {
            var userId = CurrentUserId;
            if (userId == null) return Unauthorized(new { success = false, answer = "انتهت الجلسة. سجّل الدخول مجدداً." });
            if (!ModelState.IsValid)
                return BadRequest(new { success = false, answer = "تحقق من السؤال ثم حاول مجدداً." });

            var pageNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Home/Index"] = "صفحة فحص التداخلات الدوائية",
                ["Home/Result"] = "صفحة نتيجة فحص التداخلات الدوائية",
                ["Home/DrugInfo"] = "صفحة معلومات الدواء",
                ["Home/MyMedications"] = "صفحة قائمة أدوية المريض",
                ["Doses/Index"] = "صفحة جرعات اليوم",
                ["Health/Index"] = "صفحة الملف الصحي",
                ["Care/Index"] = "صفحة الطبيب المتابع",
                ["Notifications/Index"] = "صفحة إشعارات العلاج"
            };

            var safePage = pageNames.TryGetValue(request.PageKey ?? "", out var pageName)
                ? pageName : "إحدى صفحات دوائي";
            var contextParts = new List<string> { $"الصفحة الحالية: {safePage}." };

            if (request.Scope == "drug")
            {
                var drugName = (request.DrugName ?? "").Trim();
                if (drugName.Length is < 2 or > 120)
                    return BadRequest(new { success = false, answer = "تعذر تحديد الدواء الحالي." });

                contextParts.Add($"المحادثة مخصصة للدواء الحالي: {drugName}.");
                var fda = await _fdaService.GetDrugDataAsync(drugName);
                var labelInteractions = fda?.Results?
                    .SelectMany(item => item.DrugInteractions ?? [])
                    .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                contextParts.Add(string.IsNullOrWhiteSpace(labelInteractions)
                    ? "لم يتوفر في نتيجة النشرة الحالية نص منظم للتداخلات؛ لا تستنتج الأمان من ذلك."
                    : $"مقتطف تداخلات من النشرة المرجعية: {labelInteractions[..Math.Min(900, labelInteractions.Length)]}");
            }
            else if (safePage == "صفحة معلومات الدواء" && !string.IsNullOrWhiteSpace(request.DrugName))
            {
                var visibleDrug = request.DrugName.Trim();
                if (visibleDrug.Length <= 120)
                    contextParts.Add($"الدواء الظاهر حالياً في الصفحة: {visibleDrug}.");
            }

            if (request.IncludeHealth)
            {
                var user = await _context.Users.AsNoTracking().Where(u => u.Id == userId.Value)
                    .Select(u => new User { DateOfBirth = u.DateOfBirth, Gender = u.Gender, IsPregnant = u.IsPregnant })
                    .SingleOrDefaultAsync();
                if (user != null)
                {
                    var medications = await _context.UserMedications.AsNoTracking()
                        .Where(m => m.UserId == userId && !m.IsStopped && m.LabelId != null && m.LabelJson != null)
                        .Select(m => m.DrugName).Take(30).ToListAsync();
                    var conditions = await _context.PatientConditions.AsNoTracking()
                        .Where(c => c.UserId == userId).Select(c => c.Code).Take(30).ToListAsync();
                    var allergies = await _context.PatientAllergies.AsNoTracking()
                        .Where(a => a.UserId == userId).Select(a => a.Name).Take(30).ToListAsync();

                    contextParts.Add("وافق المستخدم على استخدام الحد الأدنى من معلوماته الصحية لهذا السؤال.");
                    contextParts.Add($"العمر: {user.Age}؛ الجنس: {user.Gender ?? "غير محدد"}؛ الحمل: {(user.IsPregnant == true ? "نعم" : "غير مثبت")}.");
                    contextParts.Add($"الحالات: {(conditions.Count > 0 ? string.Join("، ", conditions) : "غير مسجلة")}.");
                    contextParts.Add($"الحساسيات: {(allergies.Count > 0 ? string.Join("، ", allergies) : "غير مسجلة")}.");
                    contextParts.Add($"الأدوية الحالية: {(medications.Count > 0 ? string.Join("، ", medications) : "غير مسجلة")}.");
                }
            }
            else
            {
                contextParts.Add("لم يوافق المستخدم على إرسال معلومات ملفه الصحي في هذا السؤال؛ لا تفترض أي مرض أو دواء شخصي.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(28));
            var answer = await _claudeService.AskMedicationAssistantAsync(
                request.Question, string.Join("\n", contextParts), request.Conversation, timeout.Token);
            return Json(new { success = true, answer });
        }

        // ─── Share Result ──────────────────────────────────────────────────────
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ViewShared(string token)
        {
            if (!TryHashResetToken(token,out var hash)) { ViewBag.NotFound=true; return View("SharedResult",null); }
            var now=DateTimeOffset.UtcNow;
            var search = await _context.Searches.AsNoTracking().FirstOrDefaultAsync(s =>
                s.ShareTokenHash!=null && s.ShareTokenHash.SequenceEqual(hash) && s.ShareRevokedAt==null && s.ShareExpiresAt>now);

            if (search == null)
            {
                ViewBag.NotFound = true;
                return View("SharedResult", null);
            }

            return View("SharedResult", search);
        }

        [HttpGet,Authorize(Roles=AccountRoles.Patient)]
        public async Task<IActionResult> ManageShare(int id)
        {
            var search=await _context.Searches.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==id && s.UserId==CurrentUserId);
            if(search==null)return NotFound();
            return View(new ShareManagementPage{SearchId=search.Id,Drug1Name=search.Drug1Name,Drug2Name=search.Drug2Name,
                IsActive=search.ShareTokenHash!=null&&search.ShareRevokedAt==null&&search.ShareExpiresAt>DateTimeOffset.UtcNow,
                ExpiresAt=search.ShareExpiresAt,NewShareUrl=TempData["NewShareUrl"] as string});
        }

        [HttpPost,Authorize(Roles=AccountRoles.Patient)]
        public async Task<IActionResult> CreateShare(int id,int durationDays)
        {
            if(durationDays is not (1 or 7 or 30))return BadRequest();
            var search=await _context.Searches.SingleOrDefaultAsync(s=>s.Id==id && s.UserId==CurrentUserId);
            if(search==null)return NotFound();
            var raw=RandomNumberGenerator.GetBytes(32);var token=WebEncoders.Base64UrlEncode(raw);
            search.ShareToken=null;search.ShareTokenHash=SHA256.HashData(raw);search.ShareExpiresAt=DateTimeOffset.UtcNow.AddDays(durationDays);search.ShareRevokedAt=null;
            await _context.SaveChangesAsync();
            TempData["NewShareUrl"]=BuildPublicUrl(nameof(ViewShared),new{token})?.ToString();
            TempData["Success"]="تم إنشاء رابط جديد. انسخه الآن؛ لن نعرض الرمز نفسه مرة أخرى بعد مغادرة الصفحة.";
            return RedirectToAction(nameof(ManageShare),new{id});
        }

        [HttpPost,Authorize(Roles=AccountRoles.Patient)]
        public async Task<IActionResult> RevokeShare(int id)
        {
            var search=await _context.Searches.SingleOrDefaultAsync(s=>s.Id==id && s.UserId==CurrentUserId);
            if(search==null)return NotFound();
            search.ShareRevokedAt=DateTimeOffset.UtcNow;search.ShareTokenHash=null;search.ShareToken=null;
            await _context.SaveChangesAsync();TempData["Success"]="تم إلغاء رابط المشاركة فوراً.";
            return RedirectToAction(nameof(ManageShare),new{id});
        }

        // ─── Search History ────────────────────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> History(int page=1)
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            page=Math.Clamp(page,1,100000);
            var searches = await _context.Searches.AsNoTracking()
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.SearchDate)
                .Take(1000)
                .ToListAsync();
            var grouped=searches.GroupBy(s=>s.CheckGroupId.HasValue?$"group:{s.CheckGroupId}":$"legacy:{s.Id}")
                .Select(BuildHistoryGroup).OrderByDescending(g=>g.EvaluatedAt).ToList();
            const int size=20;var pageGroups=grouped.Skip((page-1)*size).Take(size+1).ToList();
            return View(new InteractionHistoryPage {Page=page,HasNext=pageGroups.Count>size,Groups=pageGroups.Take(size).ToList()});
        }

        [HttpGet, Authorize(Roles = AccountRoles.Patient)]
        public async Task<IActionResult> HistoryResult(int id, int page = 1, CancellationToken cancellationToken = default)
        {
            if (CurrentUserId is not int userId) return RedirectToAction(nameof(Auth));
            var owned = _context.Searches.AsNoTracking().Where(search => search.UserId == userId);
            var selected = await owned.SingleOrDefaultAsync(search => search.Id == id, cancellationToken);
            if (selected == null) return NotFound();

            var results = selected.CheckGroupId is Guid groupId
                ? await owned.Where(search => search.CheckGroupId == groupId).ToListAsync(cancellationToken)
                : [selected];
            ViewData["HistoryPage"] = Math.Clamp(page, 1, 100000);
            return View(BuildHistoryGroup(results));
        }

        private static InteractionHistoryGroup BuildHistoryGroup(IEnumerable<Search> rows)
        {
            var results = rows.OrderByDescending(row => row.SearchDate).ThenByDescending(row => row.Id).ToList();
            return new InteractionHistoryGroup
            {
                Kind = results.Any(row => row.CheckKind == "multi") ? "multi" : "pair",
                Results = results,
                Severity = OverallSeverity(results.Select(row => row.Severity)),
                EvidenceStatus = results.All(row => row.EvidenceStatus == "complete") ? "complete"
                    : results.Any(row => row.EvidenceStatus == "unavailable") ? "unavailable"
                    : results.Any(row => row.EvidenceStatus == "partial") ? "partial" : "legacy",
                EvaluatedAt = results.Max(row => row.EvaluatedAt ?? new DateTimeOffset(row.SearchDate))
            };
        }

        // ─── Account / Dashboard ───────────────────────────────────────────────
        [HttpGet]
        public async Task<IActionResult> Account()
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            var user = await AccountDisplayAsync(userId.Value);
            if (user == null) return RedirectToAction("Auth");

            var accountSearches=await _context.Searches.AsNoTracking().Where(s=>s.UserId==userId).Select(s=>new{s.Id,s.CheckGroupId,s.Severity}).ToListAsync();
            var accountGroups=accountSearches.GroupBy(s=>s.CheckGroupId.HasValue?$"group:{s.CheckGroupId}":$"legacy:{s.Id}").ToList();
            ViewBag.SearchCount=accountGroups.Count;
            ViewBag.DangerCount=accountGroups.Count(g=>g.Any(s=>s.Severity is "serious" or "critical"));
            var medications = _context.UserMedications.AsNoTracking().Where(m => m.UserId == userId && !m.IsStopped);
            ViewBag.MedCount = await medications.CountAsync();
            try { ViewBag.AlertCount = (await _patientAlerts.CurrentAsync(userId.Value)).Count; }
            catch (ProtectedDataUnavailableException) { ViewBag.AlertCount = "غير متاح"; }
            var since=DateTime.Today.AddDays(-6);
            var doseStates=await _context.DoseRecords.AsNoTracking().Where(d=>d.UserId==userId && d.Day>=since).Select(d=>d.Status).ToListAsync();
            ViewBag.TakenCount=doseStates.Count(s=>s=="taken");
            ViewBag.SkippedCount=doseStates.Count(s=>s=="skipped");
            ViewBag.DoctorName=await _context.CareLinks.AsNoTracking().Where(l=>l.PatientId==userId&&l.Status=="active").Select(l=>l.Doctor.FullName).FirstOrDefaultAsync();
            var now=DoseSchedule.Now;
            var recorded=await _context.DoseRecords.AsNoTracking().Where(d=>d.UserId==userId&&d.Day==now.Date).Select(d=>new{d.MedicationId,d.Time}).ToListAsync();
            var recordedKeys=recorded.Select(d=>(d.MedicationId,d.Time)).ToHashSet();
            try
            {
                var activeMeds = await medications.Select(m => new UserMedication
                    { Id = m.Id, DrugName = m.DrugName, DailyTimes = m.DailyTimes, ScheduleKind = m.ScheduleKind,
                        DoseAmount = m.DoseAmount, DoseUnit = m.DoseUnit }).ToListAsync();
                ViewBag.NextDose=activeMeds.SelectMany(m=>DoseSchedule.Times(m).Select(t=>new{m.Id,m.DrugName,Time=t}))
                .Where(x=>string.CompareOrdinal(x.Time,now.ToString("HH:mm"))>=0&&!recordedKeys.Contains((x.Id,x.Time)))
                .OrderBy(x=>x.Time).Select(x=>$"{x.DrugName} · {x.Time}").FirstOrDefault();
            }
            catch (ProtectedDataUnavailableException) { ViewBag.NextDose = "غير متاحة"; }

            return View(user);
        }

        [HttpGet,Authorize(Roles=AccountRoles.Patient)]
        public async Task<IActionResult> Activity(string filter="all",int page=1)
        {
            if(filter is not ("all" or "medication" or "dose" or "treatment" or "care" or "check"))filter="all";
            page=Math.Clamp(page,1,10000);var id=CurrentUserId!.Value;var items=new List<AccountActivityItem>();
            if(filter is "all" or "medication")
            {
                var rows=await _context.MedicationChanges.AsNoTracking().Include(c=>c.Medication).Where(c=>c.Medication.UserId==id).OrderByDescending(c=>c.CreatedAt).Take(250).ToListAsync();
                items.AddRange(rows.Select(c=>new AccountActivityItem(c.CreatedAt,"medication","تغيير في دواء",c.Medication.DrugName+" — "+c.Reason,"fa-pills","#fbbf24")));
            }
            if(filter is "all" or "dose")
            {
                var rows=await _context.DoseChanges.AsNoTracking().Include(c=>c.Record).Where(c=>c.Record.UserId==id).OrderByDescending(c=>c.ChangedAt).Take(250).ToListAsync();
                items.AddRange(rows.Select(c=>new AccountActivityItem(c.ChangedAt,"dose","تصحيح تسجيل جرعة",c.Record.DrugName+" — "+c.Reason,"fa-clock-rotate-left","#60a5fa")));
            }
            if(filter is "all" or "treatment")
            {
                var rows=await _context.TreatmentChanges.AsNoTracking().Where(c=>c.PatientId==id).OrderByDescending(c=>c.CreatedAt).Take(250).ToListAsync();
                items.AddRange(rows.Select(c=>new AccountActivityItem(c.CreatedAt,"treatment","تعديل من الطبيب",c.DoctorName+" — "+c.Reason,"fa-user-doctor","#00c9a7")));
            }
            if(filter is "all" or "care")
            {
                var rows=await _context.CareLinkEvents.AsNoTracking().Include(e=>e.Link).Where(e=>e.Link.PatientId==id).OrderByDescending(e=>e.CreatedAt).Take(250).ToListAsync();
                items.AddRange(rows.Select(e=>new AccountActivityItem(e.CreatedAt,"care","تغيير في ربط الطبيب",CareStatus.Label(e.Status),"fa-link","#a78bfa")));
            }
            if(filter is "all" or "check")
            {
                var rows=await _context.Searches.AsNoTracking().Where(s=>s.UserId==id).OrderByDescending(s=>s.EvaluatedAt).Take(250).ToListAsync();
                items.AddRange(rows.Select(s=>new AccountActivityItem(s.EvaluatedAt??new DateTimeOffset(s.SearchDate),"check","فحص تداخلات",s.Drug1Name+" × "+s.Drug2Name,"fa-magnifying-glass","#fb7185")));
            }
            const int size=30;var ordered=items.OrderByDescending(i=>i.At).Skip((page-1)*size).Take(size+1).ToList();
            return View(new AccountActivityPage{Items=ordered.Take(size).ToList(),Filter=filter,Page=page,HasNext=ordered.Count>size});
        }

        [HttpPost]
        public async Task<IActionResult> UpdateProfile(string? userName, string? phoneNumber,
            DateTime dateOfBirth, string? gender, bool? isPregnant, string? version)
        {
            if (CurrentUserId is not int userId) return RedirectToAction("Auth");
            var user = await _context.Users.FindAsync(userId);
            if (user == null) return RedirectToAction("Auth");

            userName = userName?.Trim();
            phoneNumber = NormalizePhoneDigits(phoneNumber?.Trim() ?? "");
            var savedPhone = PhoneForSettings(user.PhoneNumber);
            if (phoneNumber.Length != 0 && phoneNumber != savedPhone && !IsJordanianMobile(phoneNumber))
                return SettingsError("اكتب رقم جوال أردنيًا من 10 أرقام يبدأ بـ 07.");

            if (!ModelState.IsValid || userName is not { Length: >= 2 and <= 100 } ||
                dateOfBirth.Date < DateTime.Today.AddYears(-120) || dateOfBirth.Date > DateTime.Today ||
                gender is not ("male" or "female"))
            {
                TempData["AccountEditError"] = "تحقق من الاسم ورقم الجوال وتاريخ الميلاد، واختر الجنس.";
                return RedirectToAction(nameof(Settings));
            }

            if (version != Convert.ToBase64String(user.HealthRowVersion))
            {
                TempData["AccountEditError"] = "تغيّرت معلومات حسابك. راجع القيم الحالية وأعد المحاولة.";
                return RedirectToAction(nameof(Settings));
            }

            user.UserName = userName;
            if (phoneNumber != savedPhone)
                user.PhoneNumber = phoneNumber.Length == 0 ? null : "+962" + phoneNumber[1..];
            user.DateOfBirth = dateOfBirth.Date;
            user.Gender = gender;
            user.IsPregnant = gender == "female" ? isPregnant : null;
            user.HealthUpdatedAt = DateTimeOffset.UtcNow;
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException)
            {
                TempData["AccountEditError"] = "تغيّرت معلومات حسابك. راجع القيم الحالية وأعد المحاولة.";
                return RedirectToAction(nameof(Settings));
            }
            await SignInUserAsync(user);
            TempData["AccountEditSuccess"] = "تم حفظ معلومات الحساب.";
            return RedirectToAction(nameof(Settings));
        }

        private static string PhoneForSettings(string? phone) =>
            phone?.StartsWith("+9627", StringComparison.Ordinal) == true && phone.Length == 13
                ? "0" + phone[4..] : phone?.TrimStart('+') ?? "";

        [HttpGet]
        public async Task<IActionResult> Settings()
        {
            var user = await AccountDisplayAsync(CurrentUserId);
            if (user == null) return RedirectToAction(nameof(Auth));
            ViewData["SettingsPhone"] = PhoneForSettings(user.PhoneNumber);
            return View(user);
        }

        private async Task<User?> AccountDisplayAsync(int? userId)
        {
            var account = _context.Users.AsNoTracking().Where(u => u.Id == userId);
            var user = await account.Select(u => new User { UserName = u.UserName, Email = u.Email, Gender = u.Gender,
                DateOfBirth = u.DateOfBirth, IsMarried = u.IsMarried, IsPregnant = u.IsPregnant,
                HealthRowVersion = u.HealthRowVersion }).SingleOrDefaultAsync();
            if (user == null) return null;

            try { user.PhoneNumber = await account.Select(u => u.PhoneNumber).SingleOrDefaultAsync(); }
            catch (ProtectedDataUnavailableException) { ViewData["AccountPhoneUnavailable"] = true; }
            return user;
        }

        [HttpPost, EnableRateLimiting("accounts")]
        public async Task<IActionResult> ChangeAccountPassword(string? currentPassword, string? password,
            string? confirmPassword, CancellationToken cancellationToken)
        {
            var user = await _context.Users.FindAsync(CurrentUserId);
            if (user == null) return RedirectToAction(nameof(Auth));
            if (!VerifyCurrentPassword(user, currentPassword))
                return SettingsError("كلمة المرور الحالية غير صحيحة.");
            if (password is not { Length: >= 8 and <= 128 } || password != confirmPassword)
                return SettingsError("اكتب كلمة مرور من 8 إلى 128 حرفًا، ثم أكّدها.");

            user.PasswordHash = _passwords.Hash(user, password);
            user.Password = string.Empty;
            user.SessionVersion++;
            await InvalidatePasswordResetLinksAsync(user.Id, cancellationToken);
            try { await _context.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateConcurrencyException) { return SettingsError("تغيّرت بيانات الحساب. أعد المحاولة."); }

            await SignInUserAsync(user);
            TempData["AccountEditSuccess"] = "تم تغيير كلمة المرور.";
            return RedirectToAction(nameof(Settings));
        }

        [HttpPost, EnableRateLimiting("passwordRecovery")]
        public async Task<IActionResult> RequestEmailChange(string? email, string? currentPassword, CancellationToken cancellationToken)
        {
            var user = await _context.Users.FindAsync(CurrentUserId);
            if (user == null) return RedirectToAction(nameof(Auth));
            if (!VerifyCurrentPassword(user, currentPassword))
                return SettingsError("كلمة المرور الحالية غير صحيحة.");

            email = email?.Trim().ToLowerInvariant();
            if (email is not { Length: > 0 and <= 254 } || !new EmailAddressAttribute().IsValid(email))
                return SettingsError("اكتب بريدًا إلكترونيًا صالحًا.");
            if (await _context.Users.AnyAsync(u => u.Email.ToLower() == email, cancellationToken))
                return SettingsError("استخدم عنوان بريد مختلفًا وغير مرتبط بحساب آخر.");

            var token = _emailChangeProtector.Protect(
                JsonSerializer.Serialize(new PendingEmailChange(user.Id, user.SessionVersion, email)), TimeSpan.FromMinutes(30));
            var url = BuildPublicUrl(nameof(ConfirmEmailChange), new { token });
            if (!Uri.TryCreate(url, UriKind.Absolute, out var confirmationUri) ||
                (confirmationUri.Scheme != Uri.UriSchemeHttps && !confirmationUri.IsLoopback) ||
                !await _resetEmails.SendEmailChangeAsync(email, confirmationUri.AbsoluteUri, cancellationToken))
                return SettingsError("تعذّر إرسال رابط تأكيد البريد. حاول لاحقًا.");

            TempData["AccountEditSuccess"] = "أرسلنا رابط تأكيد إلى البريد الجديد. افتحه وأنت مسجّل الدخول بالحساب نفسه.";
            return RedirectToAction(nameof(Settings));
        }

        [HttpGet]
        public IActionResult ConfirmEmailChange(string? token)
        {
            var change = ReadPendingEmailChange(token);
            if (change == null) return SettingsError("رابط تأكيد البريد غير صالح لهذا الحساب أو انتهت مدته.");
            return View(model: token);
        }

        [HttpPost, ActionName(nameof(ConfirmEmailChange)), EnableRateLimiting("accounts")]
        public async Task<IActionResult> ApplyEmailChange(string? token, CancellationToken cancellationToken)
        {
            var change = ReadPendingEmailChange(token);
            if (change == null) return SettingsError("رابط تأكيد البريد غير صالح لهذا الحساب أو انتهت مدته.");

            return await _context.Database.CreateExecutionStrategy().ExecuteAsync<IActionResult>(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
                var user = await _context.Users.SingleOrDefaultAsync(u => u.Id == change.UserId, cancellationToken);
                if (user == null || user.SessionVersion != change.SessionVersion)
                    return SettingsError("انتهت صلاحية رابط تأكيد البريد. اطلب رابطًا جديدًا.");
                if (await _context.Users.AnyAsync(u => u.Email.ToLower() == change.Email, cancellationToken))
                    return SettingsError("هذا البريد غير متاح. اختر بريدًا آخر.");

                user.Email = change.Email;
                user.EmailConfirmed = true;
                user.SessionVersion++;
                await InvalidatePasswordResetLinksAsync(user.Id, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await SignInUserAsync(user);
                TempData["AccountEditSuccess"] = "تم تأكيد البريد الإلكتروني الجديد.";
                return RedirectToAction(nameof(Settings));
            });
        }

        private sealed record PendingEmailChange(int UserId, int SessionVersion, string Email);

        private PendingEmailChange? ReadPendingEmailChange(string? token)
        {
            if (token is not { Length: > 0 and <= 2048 }) return null;
            try
            {
                var change = JsonSerializer.Deserialize<PendingEmailChange>(_emailChangeProtector.Unprotect(token));
                return change?.UserId == CurrentUserId ? change : null;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { return null; }
        }

        private bool VerifyCurrentPassword(User user, string? password) =>
            password is { Length: > 0 and <= 128 } && _passwords.Verify(user, password) != PasswordVerificationResult.Failed;

        private async Task InvalidatePasswordResetLinksAsync(int userId, CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var tokens = await _context.PasswordResetTokens.Where(t => t.UserId == userId && t.UsedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var token in tokens) token.UsedAt = now;
        }

        private IActionResult SettingsError(string message)
        {
            TempData["AccountEditError"] = message;
            return RedirectToAction(nameof(Settings));
        }

        // Compatibility route: old links lead to the reviewed application workflow.
        [HttpGet]
        public IActionResult DoctorInfo() => RedirectToAction("Apply", "Doctor");
        [HttpPost]
        public IActionResult DoctorInfoLegacy() => BadRequest("استخدم نموذج طلب اعتماد الطبيب الجديد.");

        // ─── Gemini API Diagnostic ─────────────────────────────────────────────
        [HttpGet]
        [Authorize(Roles="Admin")]
        public async Task<IActionResult> TestApi()
        {
            var userId = CurrentUserId;
            if (userId == null) return RedirectToAction("Auth");

            try
            {
                var answer = await _claudeService.AskFollowUpAsync(
                    "قل فقط: مرحبا، أنا أعمل بشكل صحيح.",
                    "اختبار الاتصال");
                return Content($"✅ خدمة التحليل تعمل.\nالرد: {answer}", "text/plain; charset=utf-8");
            }
            catch (Exception ex)
            {
                return Content($"❌ خطأ في خدمة التحليل:\n{ex.Message}", "text/plain; charset=utf-8");
            }
        }

        // ─── Helpers ───────────────────────────────────────────────────────────
        private static string SourceSummary(string evidenceStatus)=>evidenceStatus switch
        {
            "complete"=>"التحليل المساعد + أقسام التداخلات المرجعية",
            "partial"=>"التحليل المساعد + بيانات مرجعية جزئية",
            _=>"مصادر غير مكتملة"
        };

        private static string OverallSeverity(IEnumerable<string?> values)
            => InteractionSeverity.Overall(values);

        private const string ClinicalUnavailableNotice = "تعذّر تحميل الملف الصحي والأدوية المحفوظة. لم تُقيّم الملاءمة الشخصية أو التداخلات مع الأدوية المحفوظة.";
        private const string UnlinkedMedicationsNotice = "بعض الأدوية في قائمتك دون نشرة مرتبطة، لذا لم تُراجع تداخلاتها.";

        private InteractionEvidenceResult WithClinicalAvailability(InteractionEvidenceResult evidence)
        {
            var notice = ViewData["ClinicalDataUnavailable"] is true ? ClinicalUnavailableNotice
                : ViewData["UnlinkedMedications"] is true ? UnlinkedMedicationsNotice : null;
            if (notice is null) return evidence;
            return evidence with { Status = evidence.IsComplete ? "partial" : evidence.Status,
                Severity = ViewData["UnlinkedMedications"] is true && evidence.Severity == "safe" ? "unknown" : evidence.Severity,
                Note = notice + " " + evidence.Note };
        }

        private async Task<(User? User, List<string> SavedMedications, string Context)> LoadClinicalInputsAsync(int userId)
        {
            try
            {
                var user = await _context.Users.AsNoTracking().Where(u => u.Id == userId)
                    .Select(u => new User { DateOfBirth = u.DateOfBirth, Gender = u.Gender,
                        IsPregnant = u.IsPregnant, MedicalConditions = u.MedicalConditions }).SingleOrDefaultAsync();
                var saved = await _context.UserMedications.AsNoTracking().Where(m => m.UserId == userId && !m.IsStopped)
                    .Select(m => new { m.DrugName, Linked = m.LabelId != null && m.LabelJson != null }).ToListAsync();
                var context = await LoadClinicalContextAsync(userId, user);
                if (saved.Any(m => !m.Linked))
                {
                    ViewData["UnlinkedMedications"] = true;
                    context += " | " + UnlinkedMedicationsNotice;
                }
                return (user, saved.Where(m => m.Linked).Select(m => m.DrugName).ToList(), context);
            }
            catch (ProtectedDataUnavailableException)
            {
                ViewData["ClinicalDataUnavailable"] = true;
                return (null, [], "تعذّر تحميل الملف الصحي والأدوية المحفوظة. قدّم معلومات عامة فقط، واذكر أن الملاءمة الشخصية والتداخلات مع الأدوية المحفوظة لم تُقيّم.");
            }
        }

        private async Task<string> LoadClinicalContextAsync(int userId,User? user)
        {
            var conditionCodes=await _context.PatientConditions.AsNoTracking().Where(c=>c.UserId==userId).Select(c=>c.Code).ToListAsync();
            var conditions=HealthCatalog.Conditions.Where(c=>conditionCodes.Contains(c.Code)).Select(c=>c.Name).ToList();
            if(!string.IsNullOrWhiteSpace(user?.MedicalConditions))conditions.Add(user.MedicalConditions.Trim());
            var allergies=await _context.PatientAllergies.AsNoTracking().Where(a=>a.UserId==userId).Take(20).ToListAsync();
            var parts=new List<string>();
            if(conditions.Count>0)parts.Add("الحالات الصحية المسجلة: "+string.Join("، ",conditions.Distinct()));
            if(allergies.Count>0)parts.Add("الحساسيات المسجلة: "+string.Join("، ",allergies.Select(a=>$"{a.Name} (المادة المرتبطة: {a.SubstanceKey??"غير محددة"}؛ التفاعل: {a.Reaction}؛ الشدة المبلغ عنها: {a.ReportedSeverity})")));
            return parts.Count==0?"لا توجد حالات أو حساسيات مسجلة؛ لا يعني ذلك عدم وجودها.":string.Join(" | ",parts);
        }

        private static string BuildPatientSnapshot(User? user)
        {
            if (user == null) return "غير محدد";
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(user.Gender))
                parts.Add(user.Gender == "female" ? "أنثى" : "ذكر");
            parts.Add($"العمر: {user.Age}");
            if (!string.IsNullOrEmpty(user.MedicalConditions))
                parts.Add(user.MedicalConditions);
            if (user.IsPregnant == true) parts.Add("حامل");
            return string.Join(" | ", parts);
        }

        private static string GetStr(JsonElement el, string prop, string fallback)
        {
            if (!el.TryGetProperty(prop, out var value)) return fallback;
            return value.ValueKind switch
            {
                JsonValueKind.String => ArabicAnalysisText.Normalize(value.GetString() ?? fallback),
                JsonValueKind.Array => string.Join("، ", value.EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : item.ToString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))),
                JsonValueKind.Null or JsonValueKind.Undefined => fallback,
                _ => value.ToString()
            };
        }

        private static string ExtractJsonBrace(string text)
        {
            text = text.Trim();
            var s = text.IndexOf('{');
            var e = text.LastIndexOf('}');
            return (s >= 0 && e > s) ? text[s..(e + 1)] : "{}";
        }

        private static string ExtractJsonArray(string text)
        {
            text = text.Trim();
            var s = text.IndexOf('[');
            var e = text.LastIndexOf(']');
            return (s >= 0 && e > s) ? text[s..(e + 1)] : "[]";
        }
    }
}
