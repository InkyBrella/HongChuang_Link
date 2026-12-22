using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HongChuangLink.Core;
using HongChuangLink.Host;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace HongChuangLink.Tests;

/// <summary>
/// P4.5-A 配对时间窗门禁与三次异常熔断锁定、配对请求存储 64 条硬上限淘汰、挑战未知设备 401 与过期 409 精确语义、
/// 持久化宿主历史对称凭证与无公钥配对路径拒绝以及六并发任务锁序无死锁压力回归测试套件。
/// </summary>
[Collection("SerialHostSuite")]
public sealed class P45ASecurityAndDeadlockTests
{
    /// <summary>
    /// 运行 P4.5-A 配对窗口熔断、容量硬上限、挑战响应状态码边界、对称路径剔除与并发锁序回归全量测试。
    /// </summary>
    [Fact]
    public async Task PairingWindowAnomalyLockoutChallengeSemanticsAndLockOrderStressAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await RunAsync(cts.Token);
    }

    /// <summary>
    /// 执行 P4.5-A 安全边界与死锁回归内部测试流程。
    /// </summary>
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await VerifyPairingWindowAndAnomalyLockoutAsync(cancellationToken);
        VerifyPairRequestStoreHardCap();
        await VerifyChallengeUnknownDeviceAnd409ExpiryAsync(cancellationToken);
        await VerifyPersistentHostRejectsSymmetricAndKeylessPathsAsync(cancellationToken);
        await VerifyLockOrderDeadlockRegressionAsync(cancellationToken);

        Console.WriteLine("PASS: P4.5-A pairing window gate, 3-strike anomaly lockout, 64-entry cap, 401/409 challenge semantics, persistent symmetric removal, and 6-task lock-order stress.");
    }

    /// <summary>
    /// 验证配对时间窗默认关闭拦截、连续三次未揭示/承诺不匹配/人工拒绝/超时触发异常熔断锁死及重开窗口状态重置。
    /// </summary>
    private static async Task VerifyPairingWindowAndAnomalyLockoutAsync(CancellationToken token)
    {
        var root = CreateTempDir();
        var stateDir = Path.Combine(root, "state");
        try
        {
            var clock = new ManualClock();
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
            using var devices = new DeviceStore(stateDir, clock);
            using var shares = new ShareStore();
            var pairRequests = new PairRequestStore(clock);
            var control = new ControlChannelHub();

            var windowEvents = 0;
            pairRequests.WindowStateChanged += () =>
            {
                // Reading GetWindowStatus inside the callback also proves the event fires outside _gate.
                _ = pairRequests.GetWindowStatus();
                Interlocked.Increment(ref windowEvents);
            };

            Assert(pairRequests.RequireExplicitWindow, "RequireExplicitWindow must default to true.");
            var initialStatus = pairRequests.GetWindowStatus();
            Assert(!initialStatus.IsOpen && initialStatus.RemainingSeconds == 0 && !initialStatus.LockedOutByAnomaly,
                "Pairing window must start closed without anomaly lockout.");

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "P45A 安全测试电脑",
                Devices = devices,
                PairRequests = pairRequests,
                Control = control,
                Shares = shares,
                StorageRoot = root
            });
            await app.StartAsync(token);
            var origin = new Uri(app.Urls.Single());
            using var client = new HttpClient(CreateHandler(identity.Authority));
            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());

            Task<(HttpStatusCode Status, string Body)> PostPairRequestAsync(string instanceId, string clientName)
            {
                var np = RandomNumberGenerator.GetBytes(32);
                var commit = Sha256Hex(np);
                return SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
                {
                    Content = JsonBody(new
                    {
                        clientName,
                        platform = "harmonyos",
                        clientInstanceId = instanceId,
                        commit,
                        clientPublicKey = phoneSpki
                    })
                }, token);
            }

            // 1) Request before opening the pairing window must be rejected with 403 pairing_window_closed.
            var closedResp = await PostPairRequestAsync("p45a-window-inst", "nova 14 Ultra");
            Assert(closedResp.Status == HttpStatusCode.Forbidden && Prop(closedResp.Body, "code") == "pairing_window_closed",
                $"Closed window must return 403 pairing_window_closed (got {(int)closedResp.Status} {closedResp.Body}).");
            Assert(pairRequests.StoredCount == 0, "Rejected request when window is closed must not enter store.");

            // 2) Open window and repeatedly draw Ns from the same (remoteIp, instanceId) without revealing:
            //    1st -> 201 (0 failures)
            //    2nd -> 201 (replaces 1st awaiting_reveal -> 1 failure)
            //    3rd -> 201 (replaces 2nd awaiting_reveal -> 2 failures)
            //    4th -> 403 pairing_window_closed (replaces 3rd awaiting_reveal -> 3rd failure trips lockout!)
            pairRequests.OpenPairingWindow();
            var openedStatus = pairRequests.GetWindowStatus();
            Assert(openedStatus.IsOpen && openedStatus.RemainingSeconds == 120 && openedStatus.FailureCount == 0 &&
                   !openedStatus.LockedOutByAnomaly, "Newly opened pairing window must report 120s and 0 failures.");

            var first = await PostPairRequestAsync("p45a-mitm-inst", "nova 14 Ultra");
            Assert(first.Status == HttpStatusCode.Created, $"1st request must return 201 (got {first.Status}).");
            var afterFirst = pairRequests.GetWindowStatus();
            Assert(afterFirst.IsOpen && afterFirst.FailureCount == 0 && afterFirst.NegotiatingCount == 1 &&
                   afterFirst.LatestNegotiatingClient is not null &&
                   afterFirst.LatestNegotiatingClient.Contains("nova 14 Ultra", StringComparison.Ordinal),
                "1st unrevealed request must show NegotiatingCount == 1 and 0 failures.");
            Assert(pairRequests.StoredCount == 1, "Store must hold 1 active entry after 1st request.");

            var second = await PostPairRequestAsync("p45a-mitm-inst", "nova 14 Ultra");
            Assert(second.Status == HttpStatusCode.Created, $"2nd replacement must return 201 (got {second.Status}).");
            var afterSecond = pairRequests.GetWindowStatus();
            Assert(afterSecond.IsOpen && afterSecond.FailureCount == 1 && afterSecond.NegotiatingCount == 1 &&
                   pairRequests.StoredCount == 1,
                "2nd unrevealed replacement must delete the superseded entry and count failure #1.");

            var third = await PostPairRequestAsync("p45a-mitm-inst", "nova 14 Ultra");
            Assert(third.Status == HttpStatusCode.Created, $"3rd replacement must return 201 (got {third.Status}).");
            var afterThird = pairRequests.GetWindowStatus();
            Assert(afterThird.IsOpen && afterThird.FailureCount == 2 && afterThird.NegotiatingCount == 1 &&
                   pairRequests.StoredCount == 1,
                "3rd unrevealed replacement must delete the superseded entry and count failure #2.");

            var fourth = await PostPairRequestAsync("p45a-mitm-inst", "nova 14 Ultra");
            Assert(fourth.Status == HttpStatusCode.Forbidden && Prop(fourth.Body, "code") == "pairing_window_closed",
                $"4th replacement must trip the 3-strike lockout and return 403 pairing_window_closed (got {(int)fourth.Status} {fourth.Body}).");
            Assert(Prop(fourth.Body, "ns") is null, "4th locked-out attempt must not leak a server nonce.");

            var lockedStatus = pairRequests.GetWindowStatus();
            Assert(!lockedStatus.IsOpen && lockedStatus.RemainingSeconds == 0 &&
                   lockedStatus.FailureCount == PairRequestStore.MaxWindowFailures &&
                   lockedStatus.LockedOutByAnomaly && lockedStatus.NegotiatingCount == 0 &&
                   pairRequests.StoredCount == 0,
                "3-strike anomaly lockout must close window, set LockedOutByAnomaly, and purge awaiting_reveal entries.");
            Assert(Volatile.Read(ref windowEvents) >= 5, "WindowStateChanged must fire on window open, creates, and lockout.");

            // Re-opening the window clears failure count & anomaly flag; also verify CommitMismatch + Reject + expiry strikes.
            pairRequests.OpenPairingWindow(TimeSpan.FromMinutes(5));
            var reopened = pairRequests.GetWindowStatus();
            Assert(reopened.IsOpen && !reopened.LockedOutByAnomaly && reopened.FailureCount == 0,
                "OpenPairingWindow must reset FailureCount and LockedOutByAnomaly.");

            // Strike 1 via CommitMismatch (entry removed immediately).
            var mismatchCreate = await PostPairRequestAsync("p45a-mismatch", "篡改端");
            Assert(mismatchCreate.Status == HttpStatusCode.Created, "CommitMismatch setup request must return 201.");
            var mismatchId = Prop(mismatchCreate.Body, "requestId")!;
            var mismatchTok = Prop(mismatchCreate.Body, "pollToken")!;
            var badReveal = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{mismatchId}/reveal"))
            {
                Content = JsonBody(new { np = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant() })
            };
            badReveal.Headers.Add("X-Pair-Token", mismatchTok);
            var badRevealResp = await SendAsync(client, badReveal, token);
            Assert(badRevealResp.Status == HttpStatusCode.BadRequest && pairRequests.GetWindowStatus().FailureCount == 1 &&
                   pairRequests.StoredCount == 0,
                "CommitMismatch must remove the entry and record window failure #1.");

            // Strike 2 via operator Reject.
            var rejectNp = RandomNumberGenerator.GetBytes(32);
            var rejectCreate = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
            {
                Content = JsonBody(new
                {
                    clientName = "被拒端",
                    platform = "harmonyos",
                    clientInstanceId = "p45a-reject",
                    commit = Sha256Hex(rejectNp),
                    clientPublicKey = phoneSpki
                })
            }, token);
            var rejectId = Prop(rejectCreate.Body, "requestId")!;
            var rejectTok = Prop(rejectCreate.Body, "pollToken")!;
            var okReveal = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{rejectId}/reveal"))
            {
                Content = JsonBody(new { np = Convert.ToHexString(rejectNp).ToLowerInvariant() })
            };
            okReveal.Headers.Add("X-Pair-Token", rejectTok);
            Assert((await SendAsync(client, okReveal, token)).Status == HttpStatusCode.OK, "Valid reveal must succeed.");
            Assert(pairRequests.Reject(rejectId) && pairRequests.GetWindowStatus().FailureCount == 2,
                "Operator Reject must record window failure #2.");

            // Strike 3 via StatusAwaitingReveal timeout expiry while the 5-minute window is still open.
            var timeoutCreate = await PostPairRequestAsync("p45a-timeout", "超时端");
            Assert(timeoutCreate.Status == HttpStatusCode.Created, "Timeout setup request must return 201.");
            clock.Advance(PairRequestStore.Lifetime + TimeSpan.FromSeconds(1));
            var statusAfterTimeout = pairRequests.GetWindowStatus();
            Assert(!statusAfterTimeout.IsOpen && statusAfterTimeout.LockedOutByAnomaly &&
                   statusAfterTimeout.FailureCount == 3 && statusAfterTimeout.NegotiatingCount == 0,
                "Expiring an unrevealed request must record strike #3 and lock out the window.");

            // 3) Negative regression: Create -> Reveal -> same-source Create (revealed-replacement grinding bypass).
            //    Must increment FailureCount on every replacement and trip anomaly lockout on the 4th request.
            pairRequests.OpenPairingWindow();
            async Task<(HttpStatusCode Status, string Body, string? RequestId, string? PollToken)> PostAndRevealAsync(
                string instanceId, string clientName)
            {
                var npBytes = RandomNumberGenerator.GetBytes(32);
                var createResp = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
                {
                    Content = JsonBody(new
                    {
                        clientName,
                        platform = "harmonyos",
                        clientInstanceId = instanceId,
                        commit = Sha256Hex(npBytes),
                        clientPublicKey = phoneSpki
                    })
                }, token);
                if (createResp.Status != HttpStatusCode.Created)
                {
                    return (createResp.Status, createResp.Body, null, null);
                }

                var reqId = Prop(createResp.Body, "requestId")!;
                var pTok = Prop(createResp.Body, "pollToken")!;
                var revealMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{reqId}/reveal"))
                {
                    Content = JsonBody(new { np = Convert.ToHexString(npBytes).ToLowerInvariant() })
                };
                revealMsg.Headers.Add("X-Pair-Token", pTok);
                var revResp = await SendAsync(client, revealMsg, token);
                Assert(revResp.Status == HttpStatusCode.OK, $"Reveal for {instanceId} must succeed (got {revResp.Status}).");
                return (createResp.Status, createResp.Body, reqId, pTok);
            }

            var revealGrindIssued = 0;
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                var res = await PostAndRevealAsync("p45a-reveal-grind", "撞码攻击者");
                if (res.Status == HttpStatusCode.Created)
                {
                    revealGrindIssued++;
                }
                else
                {
                    Assert(res.Status == HttpStatusCode.Forbidden && Prop(res.Body, "code") == "pairing_window_closed" &&
                           Prop(res.Body, "ns") is null,
                        $"Revealed-replacement attempt #{attempt} must lock out with 403 pairing_window_closed and no ns.");
                }
            }

            var afterRevealGrind = pairRequests.GetWindowStatus();
            Assert(revealGrindIssued == PairRequestStore.MaxWindowIssuances && !afterRevealGrind.IsOpen &&
                   afterRevealGrind.LockedOutByAnomaly && afterRevealGrind.FailureCount >= PairRequestStore.MaxWindowFailures &&
                   pairRequests.GetPending().Count == 0,
                $"Create->Reveal->Create grinding must issue at most {PairRequestStore.MaxWindowIssuances} Ns, lock out, and clear pending prompts (issued={revealGrindIssued}, failures={afterRevealGrind.FailureCount}).");

            // 4) Negative regression: Create -> Reveal -> /cancel -> Create bypass must count every cancel and lock out.
            pairRequests.OpenPairingWindow();
            var cancelGrindIssued = 0;
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                var res = await PostAndRevealAsync("p45a-cancel-grind", "取消绕过攻击者");
                if (res.Status == HttpStatusCode.Created)
                {
                    cancelGrindIssued++;
                    var cancelMsg = new HttpRequestMessage(HttpMethod.Post,
                        new Uri(origin, $"/v1/pair/requests/{res.RequestId}/cancel"));
                    cancelMsg.Headers.Add("X-Pair-Token", res.PollToken!);
                    var cancelResp = await SendAsync(client, cancelMsg, token);
                    Assert(cancelResp.Status == HttpStatusCode.OK, $"Cancel #{attempt} must succeed.");
                }
                else
                {
                    Assert(res.Status == HttpStatusCode.Forbidden && Prop(res.Body, "code") == "pairing_window_closed",
                        $"Post-cancel attempt #{attempt} must return 403 pairing_window_closed.");
                }
            }

            var afterCancelGrind = pairRequests.GetWindowStatus();
            Assert(cancelGrindIssued == PairRequestStore.MaxWindowIssuances && !afterCancelGrind.IsOpen &&
                   afterCancelGrind.LockedOutByAnomaly && afterCancelGrind.FailureCount >= PairRequestStore.MaxWindowFailures,
                $"Create->Reveal->Cancel grinding must cap Ns at {PairRequestStore.MaxWindowIssuances} and trip anomaly lockout.");

            // 5) Negative regression: Operator Approve immediately closes the pairing window to new Create requests
            //    while still allowing Poll + /ack on the approved request.
            pairRequests.OpenPairingWindow();
            var legit = await PostAndRevealAsync("p45a-legit-approve", "合法手机");
            Assert(legit.Status == HttpStatusCode.Created && legit.RequestId is not null, "Legit create+reveal must succeed.");
            Assert(pairRequests.Approve(legit.RequestId), "Operator Approve must succeed.");
            var afterApproveStatus = pairRequests.GetWindowStatus();
            Assert(!afterApproveStatus.IsOpen && !afterApproveStatus.LockedOutByAnomaly,
                "Approve must immediately close the pairing window without marking anomaly lockout.");
            var sneakResp = await PostPairRequestAsync("p45a-sneak-after-approve", "趁机插入端");
            Assert(sneakResp.Status == HttpStatusCode.Forbidden && Prop(sneakResp.Body, "code") == "pairing_window_closed",
                "New Create after Approve must be rejected with 403 pairing_window_closed.");
            var ackMsg = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, $"/v1/pair/requests/{legit.RequestId}/ack"));
            ackMsg.Headers.Add("X-Pair-Token", legit.PollToken!);
            var ackResp = await SendAsync(client, ackMsg, token);
            Assert(ackResp.Status == HttpStatusCode.OK, "Approved request must still complete /ack after window closes.");

            // 6) Red-Team regression #1: Stale expired awaiting_reveal entries from Window 1 must NOT poison
            //    or instantly lock out a freshly reopened Window 2.
            pairRequests.OpenPairingWindow(TimeSpan.FromSeconds(30));
            Assert((await PostPairRequestAsync("p45a-stale-1", "旧窗端1")).Status == HttpStatusCode.Created, "Stale 1 created.");
            Assert((await PostPairRequestAsync("p45a-stale-2", "旧窗端2")).Status == HttpStatusCode.Created, "Stale 2 created.");
            var (stale3Outcome, _) = pairRequests.Create("旧窗端3", "harmonyos", "10.0.0.3", "p45a-stale-3",
                Sha256Hex(RandomNumberGenerator.GetBytes(32)), phoneSpki);
            Assert(stale3Outcome == PairCreateOutcome.Created, "Stale 3 created from distinct IP.");
            clock.Advance(PairRequestStore.Lifetime + TimeSpan.FromSeconds(10));
            pairRequests.OpenPairingWindow();
            var freshStatus = pairRequests.GetWindowStatus();
            Assert(freshStatus.IsOpen && !freshStatus.LockedOutByAnomaly && freshStatus.FailureCount == 0 &&
                   freshStatus.IssuedCount == 0 && freshStatus.NegotiatingCount == 0,
                "Freshly opened Window 2 must start clean with 0 failures and not be poisoned by expired Window 1 entries.");

            // 7) Red-Team regression #2: Approving phone A rejects competing StatusPending phone B immediately.
            var phoneA = await PostAndRevealAsync("p45a-comp-a", "合法手机A");
            var phoneB = await PostAndRevealAsync("p45a-comp-b", "竞争设备B");
            Assert(phoneA.Status == HttpStatusCode.Created && phoneB.Status == HttpStatusCode.Created, "Both A and B pending.");
            Assert(pairRequests.Approve(phoneA.RequestId), "Approve A succeeds.");
            var pendingAfterApproveA = pairRequests.GetPending();
            Assert(pendingAfterApproveA.Count == 1 && pendingAfterApproveA[0].RequestId == phoneA.RequestId &&
                   pendingAfterApproveA[0].IsApprovedAwaitingPhone,
                "Approving A must reject competing pending prompt B so only approved A stays in the banner.");
            var pollB = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/v1/pair/requests/{phoneB.RequestId}"));
            pollB.Headers.Add("X-Pair-Token", phoneB.PollToken!);
            var pollBResp = await SendAsync(client, pollB, token);
            Assert(pollBResp.Status == HttpStatusCode.OK && Prop(pollBResp.Body, "status") == PairRequestStore.StatusRejected,
                "Competing pending request B must report rejected after A is approved.");

            // 8) Red-Team regression #3: Reject/CancelByClient cannot corrupt an entry while Acknowledge is committing outside _gate.
            var commitBlock = new ManualResetEventSlim(false);
            var commitEntered = new ManualResetEventSlim(false);
            var commitTask = Task.Run(() => pairRequests.Acknowledge(phoneA.RequestId, phoneA.PollToken, candidateId =>
            {
                commitEntered.Set();
                commitBlock.Wait(TimeSpan.FromSeconds(5));
                return true;
            }));
            Assert(commitEntered.Wait(TimeSpan.FromSeconds(5)), "Acknowledge must enter commitDevice callback.");
            Assert(!pairRequests.Reject(phoneA.RequestId), "Reject must return false while entry.Committing is true.");
            var cancelMidCommit = pairRequests.CancelByClient(phoneA.RequestId, phoneA.PollToken);
            Assert(cancelMidCommit.Outcome == PairPollOutcome.Ok && cancelMidCommit.Status == PairRequestStore.StatusApproved,
                "CancelByClient must not cancel an entry while entry.Committing is true.");
            commitBlock.Set();
            var (commitOutcome, committedDeviceId) = await commitTask;
            Assert(commitOutcome == PairAcknowledgeOutcome.Redeemed && !string.IsNullOrEmpty(committedDeviceId),
                "In-flight Acknowledge must complete cleanly with non-null DeviceId.");
            var pollAfterCommit = pairRequests.Poll(phoneA.RequestId, phoneA.PollToken, "srv", "PC");
            Assert(pollAfterCommit.Outcome == PairPollOutcome.Ok &&
                   pollAfterCommit.Response?.Status == PairRequestStore.StatusRedeemed &&
                   pollAfterCommit.Response?.DeviceId == committedDeviceId,
                "Poll after in-flight commit must preserve redeemed status and DeviceId.");

            await app.StopAsync(token);
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    /// 验证配对请求存储表在高频注入终态记录时严格遵循 64 条容量上限并按最旧终态优先淘汰。
    /// </summary>
    private static void VerifyPairRequestStoreHardCap()
    {
        var clock = new ManualClock();
        using var identity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
        using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
        var store = new PairRequestStore(clock);
        store.OpenPairingWindow(TimeSpan.FromMinutes(10));

        var tickets = new List<PairCreateTicket>();
        const int totalInjected = 80;
        for (var i = 0; i < totalInjected; i++)
        {
            store.OpenPairingWindow(TimeSpan.FromMinutes(10));
            var np = RandomNumberGenerator.GetBytes(32);
            var commit = Sha256Hex(np);
            var npHex = Convert.ToHexString(np).ToLowerInvariant();
            var (outcome, ticket) = store.Create($"手机-{i}", "harmonyos", $"10.10.{i / 200}.{i % 200 + 1}",
                $"cap-inst-{i}", commit, phoneSpki);
            Assert(outcome == PairCreateOutcome.Created && ticket is not null, $"Create #{i} must succeed.");
            Assert(store.Reveal(ticket!.RequestId, ticket.PollToken, npHex, identity.CaDerBase64,
                identity.ServerPublicKeyPin) == PairRevealOutcome.Revealed, $"Reveal #{i} must succeed.");
            Assert(store.Approve(ticket.RequestId), $"Approve #{i} must succeed.");
            var (pollOutcome, pollResp) = store.Poll(ticket.RequestId, ticket.PollToken,
                () => ($"dev-{i}", null), "srv", "PC");
            Assert(pollOutcome == PairPollOutcome.Ok && pollResp?.Status == PairRequestStore.StatusApproved &&
                   pollResp.Credential is null, $"Poll #{i} must approve with null credential.");
            Assert(store.Acknowledge(ticket.RequestId, ticket.PollToken), $"Ack #{i} must transition to redeemed.");
            Assert(store.StoredCount <= PairRequestStore.MaxStoredEntries,
                $"Store count {store.StoredCount} exceeded MaxStoredEntries ({PairRequestStore.MaxStoredEntries}) at iteration {i}.");
            tickets.Add(ticket);
        }

        Assert(store.StoredCount == PairRequestStore.MaxStoredEntries,
            $"Expected store count to cap at {PairRequestStore.MaxStoredEntries}, got {store.StoredCount}.");

        var evictedCount = totalInjected - PairRequestStore.MaxStoredEntries;
        for (var i = 0; i < evictedCount; i++)
        {
            var (outcome, _) = store.Poll(tickets[i].RequestId, tickets[i].PollToken,
                () => throw new InvalidOperationException("Must not issue"), "srv", "PC");
            Assert(outcome == PairPollOutcome.NotFound, $"Oldest terminal request #{i} must have been evicted.");
        }

        for (var i = evictedCount; i < totalInjected; i++)
        {
            var (outcome, resp) = store.Poll(tickets[i].RequestId, tickets[i].PollToken,
                () => throw new InvalidOperationException("Must not issue"), "srv", "PC");
            Assert(outcome == PairPollOutcome.Ok && resp?.Status == PairRequestStore.StatusRedeemed,
                $"Recent terminal request #{i} must remain retained.");
        }
    }

    /// <summary>
    /// 验证挑战接口对非法格式返回 400、未知设备返回 401 <c>device_unknown</c>、超时或被挤出挑战返回 409 <c>challenge_expired</c> 及重新挑战恢复会话。
    /// </summary>
    private static async Task VerifyChallengeUnknownDeviceAnd409ExpiryAsync(CancellationToken token)
    {
        var root = CreateTempDir();
        var stateDir = Path.Combine(root, "state");
        try
        {
            var clock = new ManualClock();
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
            using var devices = new DeviceStore(stateDir, clock);
            using var shares = new ShareStore();
            var sessions = new DeviceSessionAuth(clock);

            using var phoneKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var phoneSpki = Convert.ToBase64String(phoneKey.ExportSubjectPublicKeyInfo());
            var added = devices.AddDevice("已配对手机", "harmonyos", "127.0.0.1", "p45a-auth-inst", phoneSpki)
                ?? throw new InvalidOperationException("Failed to add asymmetric test device.");
            var deviceId = added.DeviceId;

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "P45A 鉴权测试电脑",
                Devices = devices,
                PairRequests = new PairRequestStore(clock),
                Control = new ControlChannelHub(),
                Shares = shares,
                StorageRoot = root,
                Sessions = sessions
            });
            await app.StartAsync(token);
            var origin = new Uri(app.Urls.Single());
            using var client = new HttpClient(CreateHandler(identity.Authority));

            var nonce = RandomNumberGenerator.GetBytes(32);
            var nonceHex = Convert.ToHexString(nonce).ToLowerInvariant();

            // Malformed deviceId (empty or oversized) still returns 400 invalid_challenge_request.
            var emptyDevChallenge = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId = "   ", clientNonce = nonceHex })
                }, token);
            Assert(emptyDevChallenge.Status == HttpStatusCode.BadRequest &&
                   Prop(emptyDevChallenge.Body, "code") == "invalid_challenge_request",
                "Blank deviceId must return 400 invalid_challenge_request.");

            var overlongDevChallenge = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId = new string('x', 65), clientNonce = nonceHex })
                }, token);
            Assert(overlongDevChallenge.Status == HttpStatusCode.BadRequest &&
                   Prop(overlongDevChallenge.Body, "code") == "invalid_challenge_request",
                "Overlong deviceId must return 400 invalid_challenge_request.");

            // 4a) Unknown well-formed deviceId returns 401 device_unknown.
            var unknownChallenge = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId = "unknown-unpaired-device", clientNonce = nonceHex })
                }, token);
            Assert(unknownChallenge.Status == HttpStatusCode.Unauthorized &&
                   Prop(unknownChallenge.Body, "code") == "device_unknown",
                $"Unknown deviceId must return 401 device_unknown (got {(int)unknownChallenge.Status} {unknownChallenge.Body}).");

            // 4b) Expired challenge returns 409 challenge_expired (not 401), and re-challenging recovers session.
            var chal1 = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId, clientNonce = nonceHex })
                }, token);
            Assert(chal1.Status == HttpStatusCode.OK, "Known device challenge must return 200.");
            var chal1Id = Prop(chal1.Body, "challengeId")!;
            var srvNonce1 = Convert.FromHexString(Prop(chal1.Body, "serverNonce")!);
            var transcript1 = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, nonce, srvNonce1,
                Convert.FromBase64String(identity.ServerPublicKeyPin));
            var sig1 = Convert.ToBase64String(phoneKey.SignData(transcript1, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));

            clock.Advance(DeviceSessionAuth.ChallengeLifetime + TimeSpan.FromSeconds(1));

            var expiredSessionResp = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
                {
                    Content = JsonBody(new { challengeId = chal1Id, deviceId, signature = sig1 })
                }, token);
            Assert(expiredSessionResp.Status == HttpStatusCode.Conflict &&
                   Prop(expiredSessionResp.Body, "code") == "challenge_expired",
                $"Expired challenge must return 409 challenge_expired (got {(int)expiredSessionResp.Status} {expiredSessionResp.Body}).");

            // Also verify evicted challenge (evicted by 256 pending challenges across distinct IPs) returns 409 challenge_expired.
            var chalEvict = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId, clientNonce = nonceHex })
                }, token);
            Assert(chalEvict.Status == HttpStatusCode.OK, "Challenge before eviction must succeed.");
            var evictedId = Prop(chalEvict.Body, "challengeId")!;
            var evictedSrvNonce = Convert.FromHexString(Prop(chalEvict.Body, "serverNonce")!);
            var evictedTranscript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, nonce, evictedSrvNonce,
                Convert.FromBase64String(identity.ServerPublicKeyPin));
            var evictedSig = Convert.ToBase64String(phoneKey.SignData(evictedTranscript, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));

            for (var i = 0; i < DeviceSessionAuth.MaxPendingChallenges; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1));
                var filler = sessions.IssueChallenge(deviceId, nonceHex, $"10.99.{i / 200}.{i % 200 + 1}", identity);
                Assert(filler is { RateLimited: false }, $"Filler challenge #{i} must issue.");
            }

            var evictedSessionResp = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
                {
                    Content = JsonBody(new { challengeId = evictedId, deviceId, signature = evictedSig })
                }, token);
            Assert(evictedSessionResp.Status == HttpStatusCode.Conflict &&
                   Prop(evictedSessionResp.Body, "code") == "challenge_expired",
                $"Evicted challenge must return 409 challenge_expired (got {(int)evictedSessionResp.Status} {evictedSessionResp.Body}).");

            // Re-challenge and recover session normally.
            var chalRecover = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/challenge"))
                {
                    Content = JsonBody(new { deviceId, clientNonce = nonceHex })
                }, token);
            Assert(chalRecover.Status == HttpStatusCode.OK, "Recovery challenge must succeed.");
            var recoverId = Prop(chalRecover.Body, "challengeId")!;
            var recoverSrvNonce = Convert.FromHexString(Prop(chalRecover.Body, "serverNonce")!);
            var recoverTranscript = DeviceSessionAuth.BuildClientChallengeTranscript(deviceId, nonce, recoverSrvNonce,
                Convert.FromBase64String(identity.ServerPublicKeyPin));
            var recoverSig = Convert.ToBase64String(phoneKey.SignData(recoverTranscript, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));

            var recoveredSession = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/auth/session"))
                {
                    Content = JsonBody(new { challengeId = recoverId, deviceId, signature = recoverSig })
                }, token);
            Assert(recoveredSession.Status == HttpStatusCode.OK,
                $"Re-challenging after 409 must mint a valid session (got {(int)recoveredSession.Status}).");
            var sessionToken = Prop(recoveredSession.Body, "sessionToken")!;
            var selfCheck = await SendAsync(client,
                Authorized(HttpMethod.Get, new Uri(origin, "/v1/devices/self"), sessionToken), token);
            Assert(selfCheck.Status == HttpStatusCode.OK && Prop(selfCheck.Body, "deviceId") == deviceId,
                "Recovered sessionToken must authenticate /v1/devices/self.");

            await app.StopAsync(token);
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    /// 验证持久化宿主强制拒绝缺少客户端公钥的扫码与验证码配对请求，并拒绝 43 字符对称凭证作为 Bearer 令牌访问受保护接口。
    /// </summary>
    private static async Task VerifyPersistentHostRejectsSymmetricAndKeylessPathsAsync(CancellationToken token)
    {
        var root = CreateTempDir();
        var stateDir = Path.Combine(root, "state");
        try
        {
            var clock = new ManualClock();
            using var identity = ProbeIdentity.CreateOrLoadPersistent(IPAddress.Loopback, stateDir, clock);
            using var devices = new DeviceStore(stateDir, clock);
            using var shares = new ShareStore();
            var pairRequests = new PairRequestStore(clock);
            pairRequests.OpenPairingWindow();
            var pairing = new PairingSession(clock) { RequireOperatorApproval = false };

            // Seed a legacy symmetric record directly into DeviceStore to prove BuildForPersistent ignores it as Bearer.
            var legacySymmetric = devices.AddDevice("历史对称记录手机", "harmonyos", "127.0.0.1", "legacy-sym-inst")
                ?? throw new InvalidOperationException("Failed to seed legacy symmetric device entry.");
            Assert(legacySymmetric.Credential.Length == 43, "Legacy symmetric credential fixture must be 43 chars.");

            await using var app = ProbeHost.BuildForPersistent(IPAddress.Loopback, 0, new HostContext
            {
                Identity = identity,
                DeviceName = "P45A 无对称凭证宿主",
                Devices = devices,
                PairRequests = pairRequests,
                Control = new ControlChannelHub(),
                Shares = shares,
                StorageRoot = root,
                Pairing = pairing
            });
            await app.StartAsync(token);
            var origin = new Uri(app.Urls.Single());
            using var client = new HttpClient(CreateHandler(identity.Authority));

            // 5a) POST /v1/pair without clientPublicKey returns 400 invalid_public_key (even with a valid QR token).
            var qrPayload = pairing.Issue(origin.GetLeftPart(UriPartial.Authority), identity.CaDerBase64,
                identity.ServerPublicKeyPin)!;
            var qrToken = Prop(qrPayload, "token")!;
            var keylessQr = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair"))
                {
                    Content = JsonBody(new { token = qrToken, clientName = "无公钥扫码手机", clientInstanceId = "no-key-qr" })
                }, token);
            Assert(keylessQr.Status == HttpStatusCode.BadRequest && Prop(keylessQr.Body, "code") == "invalid_public_key",
                $"POST /v1/pair without clientPublicKey must return 400 invalid_public_key (got {(int)keylessQr.Status} {keylessQr.Body}).");

            // 5b) POST /v1/pair/requests without clientPublicKey returns 400 invalid_public_key (while window is open).
            var np = RandomNumberGenerator.GetBytes(32);
            var keylessSas = await SendAsync(client,
                new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/v1/pair/requests"))
                {
                    Content = JsonBody(new
                    {
                        clientName = "无公钥验证码手机",
                        platform = "harmonyos",
                        clientInstanceId = "no-key-sas",
                        commit = Sha256Hex(np)
                    })
                }, token);
            Assert(keylessSas.Status == HttpStatusCode.BadRequest && Prop(keylessSas.Body, "code") == "invalid_public_key",
                $"POST /v1/pair/requests without clientPublicKey must return 400 invalid_public_key (got {(int)keylessSas.Status} {keylessSas.Body}).");

            // 5c) Historical/forged 43-char symmetric credentials MUST be rejected as Bearer tokens across endpoints.
            var forged43 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Assert(forged43.Length == 43, "Forged token must be 43 chars.");

            foreach (var candidateBearer in new[] { legacySymmetric.Credential, forged43 })
            {
                var selfResp = await SendAsync(client,
                    Authorized(HttpMethod.Get, new Uri(origin, "/v1/devices/self"), candidateBearer), token);
                Assert(selfResp.Status == HttpStatusCode.Unauthorized,
                    "Persistent host /v1/devices/self must reject 43-char symmetric bearer tokens.");

                var offersResp = await SendAsync(client,
                    Authorized(HttpMethod.Get, new Uri(origin, "/v1/offers"), candidateBearer), token);
                Assert(offersResp.Status == HttpStatusCode.Unauthorized,
                    "Persistent host /v1/offers must reject 43-char symmetric bearer tokens.");

                var wsTicketResp = await SendAsync(client,
                    Authorized(HttpMethod.Post, new Uri(origin, "/v1/auth/ws-ticket"), candidateBearer,
                        JsonBody(new { clientNonce = Sha256Hex(np) })), token);
                Assert(wsTicketResp.Status == HttpStatusCode.Unauthorized,
                    "Persistent host /v1/auth/ws-ticket must reject 43-char symmetric bearer tokens.");
            }

            await app.StopAsync(token);
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    /// 启动 6 个并发工作任务同时对会话鉴权、设备撤销重录与设备列表枚举施加压力，回归验证无 AB-BA 锁反转死锁。
    /// </summary>
    private static async Task VerifyLockOrderDeadlockRegressionAsync(CancellationToken token)
    {
        var root = CreateTempDir();
        var stateDir = Path.Combine(root, "state");
        try
        {
            using var identity = ProbeIdentity.CreateForPairing(IPAddress.Loopback);
            using var devices = new DeviceStore(stateDir);
            var sessions = new DeviceSessionAuth();

            // Wire the exact reverse path that previously caused AB-BA lock inversion between
            // DeviceSessionAuth._gate -> DeviceStore._gate and DeviceStore._gate -> DeviceSessionAuth._gate.
            devices.DeviceRevoked += sessions.RevokeDevice;
            devices.DeviceReplaced += sessions.RevokeDevice;

            const int slotCount = 4;
            var keys = new ECDsa[slotCount];
            var spkis = new string[slotCount];
            var deviceIds = new string[slotCount];
            var instanceIds = new string[slotCount];
            var pinBytes = Convert.FromBase64String(identity.ServerPublicKeyPin);

            try
            {
                for (var i = 0; i < slotCount; i++)
                {
                    keys[i] = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    spkis[i] = Convert.ToBase64String(keys[i].ExportSubjectPublicKeyInfo());
                    deviceIds[i] = $"stress-dev-{i}";
                    instanceIds[i] = $"stress-inst-{i}";
                    devices.RecordDevice(deviceIds[i], null, $"压力手机-{i}", "harmonyos", "127.0.0.1",
                        instanceIds[i], spkis[i]);
                }

                using var durationCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var stopToken = durationCts.Token;
                using var workersReady = new CountdownEvent(6);
                using var startGate = new ManualResetEventSlim(false);

                long authLoops = 0;
                long mutateLoops = 0;
                long listLoops = 0;
                var tasks = new List<Task>(6);

                // 在 2 核/4 核 CI Runner 上，ThreadPool 初始工作线程数仅等于 vCPU 数，同步紧循环会阻塞线程池爬山注入并饿死后续排队任务；
                // 因此显式使用 LongRunning 独立 OS 线程配合起跑屏障，确保 6 个线程全部就绪后再统一放行计时并发争抢。
                Task StartDedicatedWorker(Action body) =>
                    Task.Factory.StartNew(() =>
                    {
                        workersReady.Signal();
                        startGate.Wait(token);
                        body();
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                // 3 tasks hammering IssueChallenge + ExchangeSessionDetailed
                for (var worker = 0; worker < 3; worker++)
                {
                    var workerIndex = worker;
                    tasks.Add(StartDedicatedWorker(() =>
                    {
                        var clientNonce = RandomNumberGenerator.GetBytes(32);
                        var clientNonceHex = Convert.ToHexString(clientNonce).ToLowerInvariant();
                        var step = 0;
                        while (!stopToken.IsCancellationRequested)
                        {
                            var slot = (workerIndex + step++) % slotCount;
                            var devId = deviceIds[slot];
                            var remoteIp = $"10.77.{workerIndex}.{(step % 200) + 1}";
                            var challenge = sessions.IssueChallenge(devId, clientNonceHex, remoteIp, identity);
                            if (challenge is { RateLimited: false })
                            {
                                var srvNonce = Convert.FromHexString(challenge.ServerNonceHex);
                                var transcript = DeviceSessionAuth.BuildClientChallengeTranscript(devId, clientNonce,
                                    srvNonce, pinBytes);
                                var sig = Convert.ToBase64String(keys[slot].SignData(transcript,
                                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
                                var attempt = sessions.ExchangeSessionDetailed(challenge.ChallengeId, devId, sig,
                                    identity, devices.VerifyDeviceSignature);
                                if (attempt.Status == SessionExchangeStatus.Issued && attempt.Session is { } issued)
                                {
                                    _ = sessions.ResolveSessionDeviceId(issued.SessionToken);
                                }
                            }

                            Interlocked.Increment(ref authLoops);
                            Thread.Yield();
                        }
                    }));
                }

                // 2 tasks hammering RecordDevice + Revoke
                for (var worker = 0; worker < 2; worker++)
                {
                    var workerIndex = worker;
                    tasks.Add(StartDedicatedWorker(() =>
                    {
                        var step = 0;
                        while (!stopToken.IsCancellationRequested)
                        {
                            var slot = (workerIndex * 2 + (step++ % 2)) % slotCount;
                            var devId = deviceIds[slot];
                            _ = devices.Revoke(devId);
                            _ = devices.RecordDevice(devId, null, $"压力手机-{slot}", "harmonyos", "127.0.0.1",
                                instanceIds[slot], spkis[slot]);
                            Interlocked.Increment(ref mutateLoops);
                            Thread.Yield();
                        }
                    }));
                }

                // 1 task hammering GetDevices (ListDevices)
                tasks.Add(StartDedicatedWorker(() =>
                {
                    while (!stopToken.IsCancellationRequested)
                    {
                        var list = devices.GetDevices();
                        _ = list.Count;
                        Interlocked.Increment(ref listLoops);
                        Thread.Yield();
                    }
                }));

                Assert(workersReady.Wait(TimeSpan.FromSeconds(10), token),
                    "All 6 dedicated OS stress threads must start within 10 seconds.");
                durationCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                startGate.Set();

                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15), token);
                Assert(Interlocked.Read(ref authLoops) > 0 && Interlocked.Read(ref mutateLoops) > 0 &&
                       Interlocked.Read(ref listLoops) > 0,
                    $"All 6 concurrent stress workers must complete iterations without deadlock or unhandled exceptions " +
                    $"(auth={Interlocked.Read(ref authLoops)}, mutate={Interlocked.Read(ref mutateLoops)}, list={Interlocked.Read(ref listLoops)}).");
            }
            finally
            {
                foreach (var key in keys)
                {
                    key?.Dispose();
                }
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static SocketsHttpHandler CreateHandler(X509Certificate2 authority)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(authority);
        return new SocketsHttpHandler { UseProxy = false, SslOptions = { CertificateChainPolicy = policy } };
    }

    private static HttpRequestMessage Authorized(HttpMethod method, Uri uri, string bearer, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    private static StringContent JsonBody(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client,
        HttpRequestMessage request, CancellationToken token)
    {
        using (request)
        using (var response = await client.SendAsync(request, token))
        {
            return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
    }

    private static string? Prop(string json, string name)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetString()
        };
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hc-p45a-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _elapsedTicks;

        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UtcNow + TimeSpan.FromTicks(_elapsedTicks);

        public void Advance(TimeSpan delta) => _elapsedTicks += delta.Ticks;
    }
}
