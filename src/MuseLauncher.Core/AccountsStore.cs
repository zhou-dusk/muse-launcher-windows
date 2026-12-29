namespace MuseLauncher.Core;

/// <summary>保存候选成功后才发布账号快照，ID 不复用，文件损坏不能静默当作首次运行。</summary>
public sealed class AccountsStore
{
    private readonly object gate = new();
    private readonly IKeyValueStore prefs;
    private readonly Func<long, bool> isIdReserved;
    private List<Account> accounts = new();
    private long nextId = 1;
    private long currentId = -1;
    private string? loadNotice;

    public AccountsStore(IKeyValueStore store, Func<long, bool>? isIdReserved = null)
    {
        prefs = store;
        this.isIdReserved = isIdReserved ?? (_ => false);
        Load();
    }

    public void Reload() { lock (gate) Load(); }

    private void Load()
    {
        var notice = (prefs as IStoreLoadNotice)?.TakeLoadNotice();
        var raw = prefs.GetString("list", "[]");
        var parsed = AccountJsonCodec.FromJsonOrNull(raw, out var skipped);
        if (parsed == null)
        {
            var backup = AccountJsonCodec.FromJsonOrNull(prefs.GetString("list_prev", null), out skipped);
            if (backup == null) throw new StoreLoadException("账号列表与历史备份均无法解析，停止修改账号数据");
            var values = new Dictionary<string, object?>
            {
                ["list"] = AccountJsonCodec.ToJson(backup),
                ["list_corrupt"] = raw,
            };
            prefs.PutAll(values);
            parsed = backup;
            notice = "recovered";
        }
        if (skipped)
        {
            prefs.PutString("list_corrupt", raw);
            notice ??= "corrupt";
        }
        var persistedNext = prefs.GetLong("nextId", 1);
        var largest = parsed.Count == 0 ? 0 : parsed.Max(account => account.Id);
        if (largest == long.MaxValue) throw new StoreLoadException("账号 ID 已到上限，无法安全分配新环境");
        var correctedNext = Math.Max(largest + 1, Math.Max(1, persistedNext));
        if (correctedNext != persistedNext) notice ??= "corrupt";
        var loadedCurrent = prefs.GetLong("currentId", -1);
        if (!parsed.Any(account => account.Id == loadedCurrent)) loadedCurrent = parsed.Count == 0 ? -1 : parsed[0].Id;
        accounts = parsed;
        nextId = correctedNext;
        currentId = loadedCurrent;
        loadNotice = notice;
    }

    private void Persist(List<Account> candidate, long candidateNext, long candidateCurrent)
    {
        var json = AccountJsonCodec.ToJson(candidate) ?? throw new InvalidDataException("账号序列化失败");
        var values = new Dictionary<string, object?>
        {
            ["list"] = json,
            ["nextId"] = candidateNext,
            ["currentId"] = candidateCurrent,
        };
        var previous = prefs.GetString("list", null);
        if (AccountJsonCodec.FromJsonOrNull(previous) != null) values["list_prev"] = previous;
        prefs.PutAll(values);
        accounts = candidate;
        nextId = candidateNext;
        currentId = candidateCurrent;
    }

    public void Save() { lock (gate) Persist(accounts.Select(account => account.Clone()).ToList(), nextId, currentId); }
    public string? TakeLoadNotice()
    {
        lock (gate)
        {
            var notice = loadNotice;
            loadNotice = null;
            return notice;
        }
    }
    public IReadOnlyList<Account> All() { lock (gate) return accounts.Select(account => account.Clone()).ToArray(); }
    public Account? FindById(long id) { lock (gate) return accounts.FirstOrDefault(account => account.Id == id)?.Clone(); }
    public long GetCurrentId() { lock (gate) return currentId; }

    public Account AddDefault() => AddDefault(null);

    public Account AddDefault(string? inheritProxy, bool inheritForceProxy = false)
    {
        lock (gate)
        {
            var id = nextId;
            while (accounts.Any(account => account.Id == id) || isIdReserved(id))
            {
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                id = checked(id + 1);
            }
            if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
            var added = new Account(id, "Muse " + id)
            {
                Proxy = inheritProxy ?? "",
                ForceProxy = inheritForceProxy,
            };
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate.Add(added);
            Persist(candidate, checked(id + 1), id);
            return added.Clone();
        }
    }

    /// <summary>按新增窗口填写的草稿创建账号（名称为空时用默认名），并设为当前账号。</summary>
    public Account AddNew(Account draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (gate)
        {
            var id = nextId;
            while (accounts.Any(account => account.Id == id) || isIdReserved(id))
            {
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                id = checked(id + 1);
            }
            if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
            var added = new Account(id, string.IsNullOrWhiteSpace(draft.Name) ? "Muse " + id : draft.Name)
            {
                Avatar = string.IsNullOrEmpty(draft.Avatar) ? "m" : draft.Avatar,
                AvatarImage = draft.AvatarImage,
                AvatarManual = draft.AvatarManual && draft.AvatarImage.Length > 0,
                Proxy = draft.Proxy,
                UndecryptableProxySecret = draft.UndecryptableProxySecret,
                ForceProxy = draft.ForceProxy,
                Color = draft.Color,
                Role = draft.Role,
                Email = EmailHelper.Normalize(draft.Email),
                EmailManual = draft.EmailManual && EmailHelper.IsValid(draft.Email),
                Pinned = draft.Pinned,
                Tags = new List<string>(draft.Tags),
            };
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate.Add(added);
            Persist(candidate, checked(id + 1), id);
            return added.Clone();
        }
    }

    public IReadOnlyList<Account> AppendImported(IReadOnlyList<Account> drafts, Action<IReadOnlyList<Account>>? prepare = null)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        lock (gate)
        {
            if (drafts.Count > 200) throw new ArgumentOutOfRangeException(nameof(drafts), "单次最多导入 200 个账号");
            if (drafts.Count == 0) return Array.Empty<Account>();

            var candidateNext = nextId;
            var added = new List<Account>(drafts.Count);
            foreach (var draft in drafts)
            {
                ArgumentNullException.ThrowIfNull(draft);
                var id = candidateNext;
                while (accounts.Any(account => account.Id == id) || isIdReserved(id))
                {
                    if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                    id = checked(id + 1);
                }
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                added.Add(new Account(id, draft.Name)
                {
                    Avatar = draft.Avatar,
                    AvatarImage = draft.AvatarImage,
                    AvatarManual = draft.AvatarManual && draft.AvatarImage.Length > 0,
                    Proxy = draft.Proxy,
                    UndecryptableProxySecret = draft.UndecryptableProxySecret,
                    ForceProxy = draft.ForceProxy,
                    Color = draft.Color,
                    Role = draft.Role,
                    Email = EmailHelper.Normalize(draft.Email),
                    EmailManual = draft.EmailManual && EmailHelper.IsValid(draft.Email),
                    Pinned = draft.Pinned,
                    Tags = new List<string>(draft.Tags),
                    Logged = false,
                });
                candidateNext = checked(id + 1);
            }

            var candidate = accounts.Select(account => account.Clone()).ToList();
            var candidateCurrent = accounts.Count == 0 ? added[0].Id : currentId;
            prepare?.Invoke(added.AsReadOnly());
            // prepare 可以保留这些草稿的引用，发布前再次深拷贝，且导入不携带登录态。
            added = added.Select(account =>
            {
                var clone = account.Clone();
                clone.Logged = false;
                return clone;
            }).ToList();
            candidate.AddRange(added);
            Persist(candidate, candidateNext, candidateCurrent);
            return added.Select(account => account.Clone()).ToArray();
        }
    }

    public void Move(long id, long targetId, bool after)
    {
        lock (gate)
        {
            var candidate = accounts.Select(account => account.Clone()).ToList();
            var index = candidate.FindIndex(account => account.Id == id);
            var targetIndex = candidate.FindIndex(account => account.Id == targetId);
            if (index < 0) throw new ArgumentOutOfRangeException(nameof(id));
            if (targetIndex < 0) throw new ArgumentOutOfRangeException(nameof(targetId));
            if (id == targetId) return;

            var insertionIndex = targetIndex + (after ? 1 : 0);
            if (index < insertionIndex) insertionIndex--;
            if (insertionIndex == index) return;

            var moved = candidate[index];
            candidate.RemoveAt(index);
            candidate.Insert(insertionIndex, moved);
            Persist(candidate, nextId, currentId);
        }
    }

    public void Update(Account updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        lock (gate)
        {
            var candidate = accounts.Select(account => account.Clone()).ToList();
            var index = candidate.FindIndex(account => account.Id == updated.Id);
            if (index < 0) throw new InvalidOperationException("账号已不存在");
            var replacement = updated.Clone();
            replacement.Logged = candidate[index].Logged;
            candidate[index] = replacement;
            Persist(candidate, nextId, currentId);
        }
    }

    public void Rename(long id, string name)
    {
        lock (gate)
        {
            var account = FindById(id);
            if (account == null) return;
            account.Name = name;
            Update(account);
        }
    }

    public void Remove(long id)
    {
        lock (gate)
        {
            if (!accounts.Any(account => account.Id == id)) return;
            var candidate = accounts.Where(account => account.Id != id).Select(account => account.Clone()).ToList();
            var selected = currentId == id ? candidate.FirstOrDefault()?.Id ?? -1 : currentId;
            Persist(candidate, nextId, selected);
        }
    }

    public void SetCurrent(long id)
    {
        lock (gate)
        {
            if (!accounts.Any(account => account.Id == id)) throw new ArgumentOutOfRangeException(nameof(id));
            if (id == currentId) return;
            prefs.PutLong("currentId", id);
            currentId = id;
        }
    }

    /// <summary>
    /// 每次进入账号识别到的邮箱：手动填写的值优先，自动识别不覆盖；
    /// 非手动时以识别结果更新；与现值相同不落盘。返回是否更新。
    /// </summary>
    public bool TrySetDetectedEmail(long id, string? email)
    {
        var normalized = EmailHelper.Normalize(email);
        // 自动识别只接受合理邮箱，假片段不落盘（手动短邮箱走 Update，不受此限）。
        if (normalized.Length == 0 || !EmailHelper.IsPlausibleDetected(normalized)) return false;
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || accounts[index].EmailManual
                || string.Equals(accounts[index].Email, normalized, StringComparison.OrdinalIgnoreCase))
                return false;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].Email = normalized;
            candidate[index].EmailManual = false;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>
    /// 自动读取到的头像：手动头像不覆盖；与现值相同不落盘。
    /// 返回是否更新，previous 为被替换的旧头像路径（调用方清理旧自动文件）。
    /// 未登录不清头像（与邮箱不同，保留已读头像）。
    /// </summary>
    public bool TrySetDetectedAvatar(long id, string? imagePath, out string previous)
    {
        previous = "";
        var path = (imagePath ?? "").Trim();
        if (path.Length == 0) return false;
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || accounts[index].AvatarManual
                || string.Equals(accounts[index].AvatarImage, path, StringComparison.OrdinalIgnoreCase))
                return false;
            previous = accounts[index].AvatarImage;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].AvatarImage = path;
            candidate[index].AvatarManual = false;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>
    /// 清除头像手动标记（用户点「重新读取头像」时调用）：保留现头像图片，
    /// 之后自动读取可覆盖。返回是否原本是手动头像。
    /// </summary>
    public bool ClearAvatarManual(long id)
    {
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || !accounts[index].AvatarManual) return false;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].AvatarManual = false;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>
    /// 检测为未登录时自动邮箱置空；手动值与标记保留（列表显示「未登录」，
    /// 重新登录后恢复显示手动值）。已为空或手动不落盘。返回是否更新。
    /// </summary>
    public bool ClearEmail(long id)
    {
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || accounts[index].EmailManual || accounts[index].Email.Length == 0)
                return false;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].Email = "";
            candidate[index].EmailManual = false;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>
    /// 全路径扫描仍读不到真邮箱时，清除已存的明显假邮箱（旧扫描切出的片段）；
    /// 手动邮箱与合理邮箱永不清除。返回是否更新。
    /// </summary>
    public bool ClearObviouslyFakeEmail(long id)
    {
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || accounts[index].EmailManual
                || !EmailHelper.IsObviouslyFake(accounts[index].Email))
                return false;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].Email = "";
            candidate[index].EmailManual = false;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>写入额度抓取结果缓存；值无变化只更新抓取时间不落盘。返回是否更新显示值。</summary>
    public bool TrySetQuota(long id, QuotaHelper.Result result)
    {
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0) return false;
            var current = accounts[index];
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (current.QuotaPercentUsed == result.PercentUsed
                && current.QuotaResetsAt == result.ResetsAt
                && current.QuotaExtraLabel == result.ExtraLabel)
            {
                current.QuotaFetchedAt = now;
                return false;
            }
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].QuotaPercentUsed = result.PercentUsed;
            candidate[index].QuotaResetsAt = result.ResetsAt;
            candidate[index].QuotaExtraLabel = result.ExtraLabel;
            candidate[index].QuotaFetchedAt = now;
            Persist(candidate, nextId, currentId);
            return true;
        }
    }

    /// <summary>额度接口 action ID 缓存（站点发版后失效，抓取失败自动重新发现）。</summary>
    public string GetQuotaActionId()
    {
        lock (gate)
        {
            var value = (prefs.GetString("quotaActionId", "") ?? "").Trim();
            return QuotaHelper.IsValidActionId(value) ? value : "";
        }
    }
    public void SetQuotaActionId(string? value)
    {
        lock (gate)
        {
            if (QuotaHelper.IsValidActionId(value))
                prefs.PutString("quotaActionId", value!.Trim());
        }
    }

    public void SetLogged(long id, bool logged)
    {
        lock (gate)
        {
            var account = accounts.FirstOrDefault(account => account.Id == id);
            if (account != null) account.Logged = logged;
        }
    }

    /// <summary>置顶/取消置顶；无变化不落盘。</summary>
    public void SetPinned(long id, bool pinned)
    {
        lock (gate)
        {
            var index = accounts.FindIndex(account => account.Id == id);
            if (index < 0 || accounts[index].Pinned == pinned) return;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate[index].Pinned = pinned;
            Persist(candidate, nextId, currentId);
        }
    }

    /// <summary>账号排序模式：resetQuota（默认）/ custom。</summary>
    public string GetAccountSortMode()
    {
        lock (gate) return AccountOrdering.NormalizeMode(prefs.GetString("accountSortMode", AccountOrdering.ModeResetQuota));
    }
    public void SetAccountSortMode(string? value)
    {
        lock (gate) prefs.PutString("accountSortMode", AccountOrdering.NormalizeMode(value));
    }

    public bool IsSidebarExpanded() { lock (gate) return prefs.GetBoolean("sidebarExpanded", false); }
    public void SetSidebarExpanded(bool value) { lock (gate) prefs.PutBoolean("sidebarExpanded", value); }

    public bool IsFullscreen() { lock (gate) return prefs.GetBoolean("fullscreen", false); }
    public void SetFullscreen(bool value) { lock (gate) prefs.PutBoolean("fullscreen", value); }

    /// <summary>侧栏背景选择：预设 id / 纯色 id / "image"；默认 E 雾灰→冰蓝渐变。</summary>
    public string GetSidebarBackground() { lock (gate) return prefs.GetString("sidebarBackground", "gradient-e") ?? "gradient-e"; }
    public void SetSidebarBackground(string? id) { lock (gate) prefs.PutString("sidebarBackground", string.IsNullOrWhiteSpace(id) ? "gradient-e" : id.Trim()); }

    /// <summary>侧栏背景图片文件名（数据目录 backgrounds 子目录内）；空 = 未选图片。</summary>
    public string GetSidebarBackgroundImage() { lock (gate) return (prefs.GetString("sidebarBackgroundImage", "") ?? "").Trim(); }
    public void SetSidebarBackgroundImage(string? fileName) { lock (gate) prefs.PutString("sidebarBackgroundImage", (fileName ?? "").Trim()); }

    /// <summary>是否播放动图头像（GIF/WebP）；默认开，关时只显示第一帧。</summary>
    public bool IsAnimatedAvatarEnabled() { lock (gate) return prefs.GetBoolean("animatedAvatar", true); }
    public void SetAnimatedAvatarEnabled(bool value) { lock (gate) prefs.PutBoolean("animatedAvatar", value); }

    /// <summary>左侧头像栏大小档位：small（默认，当前尺寸）/ medium / large。</summary>
    public string GetAvatarRailSize()
    {
        lock (gate)
        {
            var value = (prefs.GetString("avatarRailSize", "small") ?? "small").Trim().ToLowerInvariant();
            return value is "medium" or "large" ? value : "small";
        }
    }
    public void SetAvatarRailSize(string? value)
    {
        lock (gate) prefs.PutString("avatarRailSize",
            value?.Trim().ToLowerInvariant() is "medium" or "large" ? value.Trim().ToLowerInvariant() : "small");
    }

    public bool IsDarkTheme() { lock (gate) return prefs.GetBoolean("darkTheme", false); }
    public void SetDarkTheme(bool value) { lock (gate) prefs.PutBoolean("darkTheme", value); }

    public string GetDownloadDirectory() { lock (gate) return (prefs.GetString("downloadDir", "") ?? "").Trim(); }
    public void SetDownloadDirectory(string? path) { lock (gate) prefs.PutString("downloadDir", (path ?? "").Trim()); }

    public long GetLastUpdateCheckAt() { lock (gate) return prefs.GetLong("lastUpdateCheckAt", 0); }
    public void SetLastUpdateCheckAt(long unixMs) { lock (gate) prefs.PutLong("lastUpdateCheckAt", unixMs); }

    public string GetLanguage() { lock (gate) return LanguageHelper.Normalize(prefs.GetString("language", LanguageHelper.System)); }
    public void SetLanguage(string? language) { lock (gate) prefs.PutString("language", LanguageHelper.Normalize(language)); }
}
