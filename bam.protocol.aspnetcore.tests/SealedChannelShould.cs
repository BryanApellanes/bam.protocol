using System.Text;
using Bam.Encryption;
using Bam.Protocol.Sealed;
using Bam.Test;

namespace Bam.Protocol.AspNetCore.Tests;

/// <summary>
/// The stateful end of a sealed session (bam.protocol#116): numbering, the one-way-only order, ending on the first bad
/// frame, and the send limit.
/// </summary>
[UnitTestMenu("Sealed Channel Should", Selector = "sch")]
public class SealedChannelShould : UnitTestMenuContainer
{
    private const string SessionId = "00112233445566778899aabbccddeeff";

    [UnitTest]
    public void CarryARequestAndAStreamedAnswer()
    {
        When.A<SealedChannelShould>("seals a request on the client, opens it on the host, and streams a three-frame answer back",
            (test) =>
            {
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                SealedFrameOpenResult request = host.Open(client.Seal("application/json", true, Encoding.UTF8.GetBytes("{\"q\":1}")));
                List<string> parts = new List<string>();
                bool lastOnlyAtEnd = true;
                for (int index = 0; index < 3; index++)
                {
                    bool last = index == 2;
                    SealedFrameOpenResult part = client.Open(host.Seal("text/plain", last, Encoding.UTF8.GetBytes($"part{index}")));
                    parts.Add(part.Opened ? Encoding.UTF8.GetString(part.Plaintext!) : part.Refusal.ToString());
                    lastOnlyAtEnd &= part.Last == last;
                }

                return new ConversationOutcome(request.Opened ? Encoding.UTF8.GetString(request.Plaintext!) : request.Refusal.ToString(), string.Join(",", parts), lastOnlyAtEnd, client.Ended || host.Ended);
            })
            .TheTest
            .ShouldPass<ConversationOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the host reads the request ({outcome.Request})", outcome.Request == "{\"q\":1}");
                because.ItsTrue($"the client reads the stream in order ({outcome.Answer})", outcome.Answer == "part0,part1,part2");
                because.ItsTrue("only the final frame says last", outcome.LastOnlyAtEnd);
                because.ItsTrue("neither end ended the session", !outcome.EitherEnded);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EndTheSessionOnAReplayedFrame()
    {
        When.A<SealedChannelShould>("refuses a repeated frame, ends the session, and refuses even a good frame after it",
            (test) =>
            {
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                SealedFrame first = client.Seal("application/json", true, [1]);
                bool firstOpened = host.Open(first).Opened;
                client.Open(host.Seal("application/json", true, [9]));
                SealedFrame second = client.Seal("application/json", true, [2]);
                SealedFrameRefusal replay = host.Open(first).Refusal;
                SealedFrameRefusal afterwards = host.Open(second).Refusal;
                bool sealAfterEndThrows = false;
                try
                {
                    host.Seal("application/json", true, [3]);
                }
                catch (InvalidOperationException)
                {
                    sealAfterEndThrows = true;
                }

                return new EndOutcome(firstOpened, replay, afterwards, host.Ended, sealAfterEndThrows);
            })
            .TheTest
            .ShouldPass<EndOutcome>((because, outcome) =>
            {
                because.ItsTrue("the first frame opens", outcome.FirstOpened);
                because.ItsTrue($"its replay is out of sequence ({outcome.Replay})", outcome.Replay == SealedFrameRefusal.OutOfSequence);
                because.ItsTrue($"the next good frame is refused, the session having ended ({outcome.Afterwards})", outcome.Afterwards == SealedFrameRefusal.SessionEnded);
                because.ItsTrue("the host reports the session ended", outcome.Ended);
                because.ItsTrue("and will not seal on it", outcome.SealAfterEndThrows);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheSessionForAFrameMeantForAnother()
    {
        When.A<SealedChannelShould>("refuses a frame naming another session without ending this one",
            (test) =>
            {
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                SealedFrame frame = client.Seal("application/json", true, [1]);
                SealedFrameRefusal misdirected = host.Open(frame with { SessionId = "ffeeddccbbaa99887766554433221100" }).Refusal;
                bool stillOpens = host.Open(frame).Opened;
                return new MisdirectedOutcome(misdirected, stillOpens);
            })
            .TheTest
            .ShouldPass<MisdirectedOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the misdirected frame is refused ({outcome.Refusal})", outcome.Refusal == SealedFrameRefusal.WrongSession);
                because.ItsTrue("and the real one still opens", outcome.StillOpens);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EndTheSessionWhenTheTagFails()
    {
        When.A<SealedChannelShould>("refuses a frame whose content type was changed, and ends the session",
            (test) =>
            {
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                SealedFrame frame = client.Seal("application/json", true, [1]);
                SealedFrameOpenResult changed = host.Open(frame with { ContentType = "text/plain" });
                return new TamperOutcome(changed.Refusal, changed.Plaintext is null, host.Ended);
            })
            .TheTest
            .ShouldPass<TamperOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the changed frame is tampered ({outcome.Refusal})", outcome.Refusal == SealedFrameRefusal.Tampered);
                because.ItsTrue("and gives no plaintext", outcome.NoPlaintext);
                because.ItsTrue("the session ends", outcome.Ended);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SpendNoNumberOnAFrameTheCodecRefuses()
    {
        When.A<SealedChannelShould>("refuses to seal a content type with a control character, and the next frame still opens at the other end",
            (test) =>
            {
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                bool refused = Throws<ArgumentException>(() => client.Seal("application/json\nx", true, [1]));
                bool nextOpened = host.Open(client.Seal("application/json", true, [2])).Opened;
                return new RefusedSealOutcome(refused, client.Ended, nextOpened);
            })
            .TheTest
            .ShouldPass<RefusedSealOutcome>((because, outcome) =>
            {
                because.ItsTrue("the bad content type is refused", outcome.Refused);
                because.ItsTrue("without ending the session", !outcome.Ended);
                because.ItsTrue("and the next frame opens at the other end", outcome.NextOpened);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CarryOneRequestAtATime()
    {
        When.A<SealedChannelShould>("won't seal a second request before the answer ends, refuses one that arrives early, and carries the next after a streamed answer (spec section 6)",
            (test) =>
            {
                // The client end refuses to seal a second request before the first answer's last frame.
                using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                SealedFrame request = client.Seal("application/json", true, [1]);
                bool clientRefusedEarly = false;
                try
                {
                    client.Seal("application/json", true, [2]);
                }
                catch (InvalidOperationException)
                {
                    clientRefusedEarly = true;
                }

                // After a two-frame streamed answer, the next request goes through.
                bool firstOpened = host.Open(request).Opened;
                bool partOpened = client.Open(host.Seal("text/plain", false, [3])).Opened;
                bool sealBeforeLastRefused = false;
                try
                {
                    client.Seal("application/json", true, [4]);
                }
                catch (InvalidOperationException)
                {
                    sealBeforeLastRefused = true;
                }

                bool lastOpened = client.Open(host.Seal("text/plain", true, [5])).Opened;
                bool nextOpened = host.Open(client.Seal("application/json", true, [6])).Opened;

                // A host that gets a second request before it answered the first refuses it and ends the session, even
                // though the frame is well sealed (made here with the codec, as a client ignoring the rule would).
                using SealedFrameKeys keys = Keys();
                using SealedChannel strictHost = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                bool earlyFirstOpened = strictHost.Open(SealedFrameCodec.Seal(keys.ClientToServer, SessionId, FrameDirection.ClientToServer, 0, "application/json", true, [7])).Opened;
                SealedFrameOpenResult early = strictHost.Open(SealedFrameCodec.Seal(keys.ClientToServer, SessionId, FrameDirection.ClientToServer, 1, "application/json", true, [8]));
                // A host won't seal an answer with no request waiting, and a client won't seal a request that isn't last.
                using SealedChannel idleHost = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                bool idleHostRefused = Throws<InvalidOperationException>(() => idleHost.Seal("text/plain", true, [10]));
                using SealedChannel fresh = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                bool notLastRefused = Throws<ArgumentException>(() => fresh.Seal("application/json", false, [11]));
                bool freshStillSeals = !fresh.Ended && fresh.Seal("application/json", true, [12]).Sequence == 0;

                // A client refuses an answer frame when no request is outstanding, and the session ends.
                using SealedChannel waiting = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                SealedFrameOpenResult unrequested = waiting.Open(SealedFrameCodec.Seal(keys.ServerToClient, SessionId, FrameDirection.ServerToClient, 0, "text/plain", true, [13]));
                return new OneAtATimeOutcome(clientRefusedEarly, client.Ended, firstOpened && partOpened && lastOpened, sealBeforeLastRefused, nextOpened, earlyFirstOpened, early.Refusal, early.Plaintext is null, strictHost.Ended,
                    idleHostRefused, notLastRefused, freshStillSeals, unrequested.Refusal, unrequested.Plaintext is null, waiting.Ended);
            })
            .TheTest
            .ShouldPass<OneAtATimeOutcome>((because, outcome) =>
            {
                because.ItsTrue("the client won't seal a second request before the answer", outcome.ClientRefusedEarly);
                because.ItsTrue("and that doesn't end its session", !outcome.ClientEnded);
                because.ItsTrue("the request and its two-frame answer open", outcome.ConversationOpened);
                because.ItsTrue("the client won't seal between a stream's frames either", outcome.SealBeforeLastRefused);
                because.ItsTrue("after the answer's last frame the next request opens", outcome.NextOpened);
                because.ItsTrue("a host opens a first request", outcome.EarlyFirstOpened);
                because.ItsTrue($"and refuses a second one before answering ({outcome.EarlyRefusal})", outcome.EarlyRefusal == SealedFrameRefusal.AnswerPending);
                because.ItsTrue("without giving its plaintext", outcome.EarlyNoPlaintext);
                because.ItsTrue("and the session ends", outcome.StrictHostEnded);
                because.ItsTrue("a host won't seal an answer with no request waiting", outcome.IdleHostRefused);
                because.ItsTrue("a client won't seal a request that isn't last", outcome.NotLastRefused);
                because.ItsTrue("and that refusal spends no frame number", outcome.FreshStillSeals);
                because.ItsTrue($"a client refuses an answer with no request outstanding ({outcome.UnrequestedRefusal})", outcome.UnrequestedRefusal == SealedFrameRefusal.NoRequestPending);
                because.ItsTrue("without giving its plaintext", outcome.UnrequestedNoPlaintext);
                because.ItsTrue("and that session ends", outcome.WaitingEnded);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void OpenExactlyOneOfTwoFramesWithTheSameNumberArrivingTogether()
    {
        When.A<SealedChannelShould>("opens exactly one of several simultaneous copies of one frame, and the session ends (bam.protocol#116 settlement)",
            (test) =>
            {
                const int Rounds = 50;
                const int Racers = 4;
                int roundsWithOneOpen = 0;
                int roundsEnded = 0;
                for (int round = 0; round < Rounds; round++)
                {
                    using SealedChannel client = new SealedChannel(SessionId, Keys(), SealedChannelRole.Client);
                    using SealedChannel host = new SealedChannel(SessionId, Keys(), SealedChannelRole.Server);
                    SealedFrame frame = client.Seal("application/json", true, [1]);
                    using Barrier start = new Barrier(Racers);
                    bool[] opened = new bool[Racers];
                    Thread[] threads = new Thread[Racers];
                    for (int index = 0; index < Racers; index++)
                    {
                        int racer = index;
                        threads[racer] = new Thread(() =>
                        {
                            start.SignalAndWait();
                            opened[racer] = host.Open(frame).Opened;
                        });
                        threads[racer].Start();
                    }

                    foreach (Thread thread in threads)
                    {
                        thread.Join();
                    }

                    roundsWithOneOpen += opened.Count(item => item) == 1 ? 1 : 0;
                    roundsEnded += host.Ended ? 1 : 0;
                }

                return new RaceOutcome(Rounds, roundsWithOneOpen, roundsEnded);
            })
            .TheTest
            .ShouldPass<RaceOutcome>((because, outcome) =>
            {
                because.ItsTrue($"exactly one copy opened in every round ({outcome.RoundsWithOneOpen}/{outcome.Rounds})", outcome.RoundsWithOneOpen == outcome.Rounds);
                because.ItsTrue($"and the session ended in every round ({outcome.RoundsEnded}/{outcome.Rounds})", outcome.RoundsEnded == outcome.Rounds);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static SealedFrameKeys Keys()
    {
        return SealedFrameKeys.FromKeyBytes(
            Convert.FromHexString("302d7e0b718ce1c0733a0e65628c7a921ccb823440eb1ef0746f3e26bcb0cb9c"),
            Convert.FromHexString("ff4eb3ee00c513c47f7abd47e7f876747ab812d1377dbb2eccc166e421ece47a"));
    }

    private sealed record ConversationOutcome(string Request, string Answer, bool LastOnlyAtEnd, bool EitherEnded);

    private sealed record EndOutcome(bool FirstOpened, SealedFrameRefusal Replay, SealedFrameRefusal Afterwards, bool Ended, bool SealAfterEndThrows);

    private sealed record MisdirectedOutcome(SealedFrameRefusal Refusal, bool StillOpens);

    private sealed record OneAtATimeOutcome(bool ClientRefusedEarly, bool ClientEnded, bool ConversationOpened, bool SealBeforeLastRefused, bool NextOpened, bool EarlyFirstOpened, SealedFrameRefusal EarlyRefusal, bool EarlyNoPlaintext, bool StrictHostEnded,
        bool IdleHostRefused, bool NotLastRefused, bool FreshStillSeals, SealedFrameRefusal UnrequestedRefusal, bool UnrequestedNoPlaintext, bool WaitingEnded);

    private sealed record RefusedSealOutcome(bool Refused, bool Ended, bool NextOpened);

    private static bool Throws<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private sealed record RaceOutcome(int Rounds, int RoundsWithOneOpen, int RoundsEnded);

    private sealed record TamperOutcome(SealedFrameRefusal Refusal, bool NoPlaintext, bool Ended);
}
