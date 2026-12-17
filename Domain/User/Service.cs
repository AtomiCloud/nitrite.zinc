using CSharp_Result;

namespace Domain.User;

public class UserService(IUserRepository repo) : IUserService
{
  public Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<User?>> GetById(string id)
  {
    return repo.GetById(id);
  }

  public Task<Result<User?>> GetByUsername(string username)
  {
    return repo.GetByUsername(username);
  }

  public Task<Result<bool>> Exists(string username)
  {
    return repo.Exists(username);
  }

  public Task<Result<UserPrincipal>> Create(string id, UserRecord record)
  {
    return repo.Create(id, record);
  }

  public Task<Result<UserPrincipal?>> Update(string id, UserRecord record)
  {
    return repo.Update(id, record);
  }

  public Task<Result<UserPrincipal?>> AddExtraRole(string id, string role)
  {
    return repo.AddExtraRole(id, role);
  }

  public Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role)
  {
    return repo.RemoveExtraRole(id, role);
  }

  public Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled)
  {
    return repo.SetEmailNotifications(id, enabled);
  }

  public Task<Result<UserPrincipal?>> SetMarketingConsent(string id, bool enabled)
  {
    return repo.SetMarketingConsent(id, enabled);
  }

  public Task<Result<Unit?>> Delete(string id)
  {
    return repo.Delete(id);
  }
}
