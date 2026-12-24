using Deskbridge.Core.Models;

namespace Deskbridge.Core.Interfaces;

public interface IConnectionQuery
{
    IReadOnlyList<ConnectionModel> GetAll();
    IReadOnlyList<ConnectionModel> Search(string query);
    IReadOnlyList<ConnectionModel> GetByGroup(Guid groupId);
    IReadOnlyList<ConnectionModel> GetByTag(string tag);
    IReadOnlyList<ConnectionModel> GetByFilter(ConnectionFilter filter);
    /// <summary>The connections that were opened last, newest first. Leaves out those never opened.</summary>
    IReadOnlyList<ConnectionModel> GetRecent(int count = 10);
}
