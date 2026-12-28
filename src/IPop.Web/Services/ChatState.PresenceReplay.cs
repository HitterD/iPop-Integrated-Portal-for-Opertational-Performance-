using IPop.Application.Chat;
using IPop.Web.Models;

namespace IPop.Web.Services;

/// A read that carries presence (room lists, the open room) is answered with what the server held when it was asked. A push
/// that lands before the answer is installed finds nothing to patch, or is overwritten by it, and is never sent again.
/// So pushes are kept while a read is out and put on its answer as it is installed.
public partial class ChatState
{
    /// Newest push per person, numbered in arrival order. Empty whenever no read is out.
    private readonly Dictionary<Guid, (long Order, string Status)> _pushedPresence = [];
    private long _presencePushes;
    private int _presenceReads;

    private void RememberPushedPresence(Guid userId, string status)
    {
        if (_presenceReads > 0) _pushedPresence[userId] = (++_presencePushes, status);
    }

    /// Take one with `using` BEFORE the request goes out, and pass the answer through Apply where it is installed. A push
    /// older than the request is left alone: the server saves a status before it pushes it, so the answer already has it.
    private PresenceRead BeginPresenceRead() => new(this);

    private sealed class PresenceRead : IDisposable
    {
        private readonly ChatState _chat;
        private readonly long _since;
        private HashSet<Guid>? _onLeave;

        public PresenceRead(ChatState chat)
        {
            _chat = chat;
            _since = chat._presencePushes;
            chat._presenceReads++;
        }

        public List<RoomListDto> Apply(List<RoomListDto> rooms) => Replay(rooms, PatchRoomPresence);

        public ChatRoomDto Apply(ChatRoomDto room) => Replay(room, PatchMemberPresence);

        private T Replay<T>(T answer, Func<T, Guid, string, T> patch) where T : class
        {
            foreach (var (userId, push) in _chat._pushedPresence)
            {
                if (push.Order <= _since) continue;
                var patched = patch(answer, userId, push.Status);
                if (!ReferenceEquals(patched, answer) && LeaveLabel.Is(push.Status)) (_onLeave ??= []).Add(userId);
                answer = patched;
            }
            return answer;
        }

        /// Runs after the answer is installed. Someone it still showed as here has gone on leave: the day back is read
        /// from the server, as for a push that found them on screen.
        public void Dispose()
        {
            if (--_chat._presenceReads == 0) _chat._pushedPresence.Clear();
            foreach (var userId in _onLeave ?? []) _chat.RefreshBackOn(userId, LeaveLabel.Status);
        }
    }
}
