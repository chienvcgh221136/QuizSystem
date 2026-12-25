using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuizApi.Services.Tutor;
using Xunit;

namespace QuizApi.Tests
{
    public class TutorLiveRunHubTests
    {
        [Fact]
        public async Task Subscribe_ReplaysCoalescedDeltas_AndResumesLiveAfterDisconnectUsingAfterSeq()
        {
            var hub = new TutorLiveRunHub();
            Assert.True(hub.TryStartRun(userId: 10, conversationId: 5, mode: "ask", targetMessageId: null, out var run, out var existing));
            Assert.NotNull(run);
            Assert.Null(existing);

            run!.PublishStep("cache", "cache", "Tra bộ nhớ đệm", "done", "Chưa có câu phù hợp", 1);
            run.PublishDelta("Xin ");
            run.PublishDelta("chào ");

            // Subscriber 1 đọc từ đầu rồi ngắt kết nối (mô phỏng F5)
            using var sub1Cts = new CancellationTokenSource();
            var sub1Events = new List<TutorLiveRunEvent>();
            await foreach (var evt in run.SubscribeAsync(afterSeq: 0, sub1Cts.Token))
            {
                sub1Events.Add(evt);
                if (sub1Events.Count == 2)
                {
                    sub1Cts.Cancel();
                    break;
                }
            }

            Assert.Equal("data-buoc", sub1Events[0].EventType);
            Assert.Equal("delta", sub1Events[1].EventType);
            // Hai delta "Xin " + "chào " phải được gộp trong replay buffer thành "Xin chào "
            using (var doc = JsonDocument.Parse(sub1Events[1].PayloadJson))
            {
                Assert.Equal("Xin chào ", doc.RootElement.GetProperty("content").GetString());
            }

            // Sau khi subscriber 1 ngắt kết nối, server vẫn tiếp tục chạy và hoàn tất
            Assert.False(run.Token.IsCancellationRequested);
            long lastSeqSeenBySub1 = sub1Events[^1].Seq;

            run.PublishDelta("bạn!");
            run.PublishTerminal(TutorLiveRunState.Completed, "done", new { type = "done", message = "Xin chào bạn!" });

            // Subscriber 2 nối lại bằng afterSeq = 0 -> nhận đủ từ đầu với delta đã gộp
            var fullReplay = new List<TutorLiveRunEvent>();
            await foreach (var evt in run.SubscribeAsync(afterSeq: 0, CancellationToken.None))
            {
                fullReplay.Add(evt);
            }
            Assert.Equal(3, fullReplay.Count); // data-buoc + 1 delta đã gộp + done
            using (var doc = JsonDocument.Parse(fullReplay[1].PayloadJson))
            {
                Assert.Equal("Xin chào bạn!", doc.RootElement.GetProperty("content").GetString());
            }

            // Subscriber 3 nối lại bằng afterSeq = lastSeqSeenBySub1 -> chỉ nhận sự kiện mới hơn
            var partialReplay = new List<TutorLiveRunEvent>();
            await foreach (var evt in run.SubscribeAsync(afterSeq: lastSeqSeenBySub1, CancellationToken.None))
            {
                partialReplay.Add(evt);
            }
            Assert.True(partialReplay.Count >= 1);
            Assert.Equal("done", partialReplay[^1].EventType);
        }

        [Fact]
        public async Task PublishReset_ClearsPriorDeltasInReplayBuffer_SoReconnectingClientSeesOnlyFallbackAnswer()
        {
            var hub = new TutorLiveRunHub();
            Assert.True(hub.TryStartRun(10, 8, "ask", null, out var run, out _));

            run!.PublishStep("llm", "llm", "Gia sư AI đang soạn", "running", null, 0);
            run.PublishDelta("Lỗi provider 1...");
            run.PublishReset();
            run.PublishDelta("Đáp án sạch từ provider 2");
            run.PublishTerminal(TutorLiveRunState.Completed, "done", new { type = "done", message = "Đáp án sạch từ provider 2" });

            var replay = new List<TutorLiveRunEvent>();
            await foreach (var evt in run.SubscribeAsync(0, CancellationToken.None))
            {
                replay.Add(evt);
            }

            Assert.DoesNotContain(replay, e => e.PayloadJson.Contains("Lỗi provider 1", StringComparison.Ordinal));
            Assert.Contains(replay, e => e.EventType == "data-buoc");
            Assert.Contains(replay, e => e.EventType == "delta" && e.PayloadJson.Contains("Đáp án sạch từ provider 2", StringComparison.Ordinal));
            Assert.Equal("done", replay[^1].EventType);
        }

        [Fact]
        public void TryStartRun_RejectsSecondConcurrentRunOnSameConversation_AndReleasesAfterCancelOrComplete()
        {
            var hub = new TutorLiveRunHub();
            Assert.True(hub.TryStartRun(10, 1, "ask", null, out var run1, out _));

            // Trùng (UserId, ConversationId) -> từ chối và trả về RunId đang chạy
            Assert.False(hub.TryStartRun(10, 1, "continue", 55, out var run2, out var existingId));
            Assert.Null(run2);
            Assert.Equal(run1!.RunId, existingId);

            // Hội thoại khác của cùng User vẫn mở được song song
            Assert.True(hub.TryStartRun(10, 2, "ask", null, out var runOtherConv, out _));
            Assert.NotNull(runOtherConv);

            // Hủy run1 qua CancelRunsForConversation -> hủy token & nhả slot
            Assert.Equal(1, hub.CancelRunsForConversation(10, 1));
            Assert.True(run1.Token.IsCancellationRequested);
            Assert.Null(hub.GetActiveRunIdForConversation(10, 1));

            // Sau khi nhả slot, mở lượt mới trên hội thoại 1 thành công
            Assert.True(hub.TryStartRun(10, 1, "ask", null, out var run3, out _));
            Assert.NotNull(run3);
        }

        [Fact]
        public void GetRunForUser_EnforcesOwnership_ReturnsNullForOtherUser()
        {
            var hub = new TutorLiveRunHub();
            Assert.True(hub.TryStartRun(userId: 100, conversationId: 3, mode: "ask", targetMessageId: null, out var run, out _));

            Assert.Same(run, hub.GetRunForUser(100, run!.RunId));
            Assert.Null(hub.GetRunForUser(200, run.RunId));
            Assert.False(hub.CancelRunForUser(200, run.RunId));
            Assert.False(run.Token.IsCancellationRequested);

            Assert.True(hub.CancelRunForUser(100, run.RunId));
            Assert.True(run.Token.IsCancellationRequested);
        }
    }
}
