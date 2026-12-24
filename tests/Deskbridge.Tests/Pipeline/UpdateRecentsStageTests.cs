using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Pipeline;
using Deskbridge.Core.Pipeline.Stages;

namespace Deskbridge.Tests.Pipeline;

public sealed class UpdateRecentsStageTests
{
    [Fact]
    public async Task RecordsWhenTheConnectionWasUsed_WithoutSavingTheRestOfIt()
    {
        // The session's copy of the connection can be days old. Saving it would undo later edits.
        var connection = new ConnectionModel { Hostname = "h" };
        var store = Substitute.For<IConnectionStore>();
        var before = DateTime.UtcNow;

        var result = await new UpdateRecentsStage(store).ExecuteAsync(new ConnectionContext { Connection = connection });

        result.Success.Should().BeTrue();
        store.Received(1).RecordLastUsed(connection.Id, Arg.Is<DateTime>(t => t >= before && t <= DateTime.UtcNow));
        store.DidNotReceiveWithAnyArgs().Save(default!);
    }

    [Fact]
    public void StageOrderIs400()
    {
        var stage = new UpdateRecentsStage(Substitute.For<IConnectionStore>());
        stage.Order.Should().Be(400);
        stage.Name.Should().Be("UpdateRecents");
    }
}
