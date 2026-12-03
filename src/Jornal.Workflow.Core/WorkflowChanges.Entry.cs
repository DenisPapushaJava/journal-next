namespace Jornal.Workflow.Core;

public static partial class WorkflowChanges
{
    public static WorkflowWorkspace CreateOrderFromNames(WorkflowWorkspace workspace, string managerName, string customerName,
        Guid actorId, DateTimeOffset at, out Guid orderId)
    {
        var (next, manager) = ResolveManagerName(workspace, managerName);
        // Resolving names and creating the order are a single workspace change, with the active actor as the initial technologist.
        return CreateOrder(next, customerName, manager.Id, actorId, actorId, at, out orderId);
    }

    public static WorkflowWorkspace UpdateOrderFromManagerName(WorkflowWorkspace workspace, Guid orderId, long expectedVersion,
        string? managerName, Guid technologistId, string? blcb, Guid actorId, DateTimeOffset at, string? customerName = null,
        bool updateManagerSpelling = false)
    {
        var order = RequireActiveOrder(workspace, orderId, expectedVersion);
        var (next, manager) = managerName is null && updateManagerSpelling ? (workspace, workspace.Employees.Single(e => e.Id == order.ManagerId)) :
            ResolveManagerName(workspace, managerName, updateManagerSpelling ? order.ManagerId : null);
        Guid? customerId = null;
        if (customerName?.Trim() is { } name)
        {
            var current = workspace.Customers.Single(c => c.Id == order.CustomerId);
            if (name != current.Name)
            {
                if (name.Equals(current.Name, StringComparison.OrdinalIgnoreCase))
                {
                    ValidateCustomerName(name);
                    if (next.Customers.Any(c => c.Id != current.Id && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        throw new WorkflowValidationException("В справочнике уже есть несколько заказчиков с таким названием. Уточните название заказчика.");
                    next = next with { Customers = next.Customers.Select(c => c.Id == current.Id ? c with { Name = name } : c).ToArray() };
                }
                else
                {
                    var (withCustomer, customer) = ResolveCustomerName(next, name);
                    next = withCustomer;
                    customerId = customer.Id;
                }
            }
        }
        return UpdateOrder(next, orderId, expectedVersion, manager.Id, technologistId, blcb, actorId, at, customerId);
    }

    private static (WorkflowWorkspace Workspace, Customer Customer) ResolveCustomerName(WorkflowWorkspace workspace, string name)
    {
        name = name?.Trim() ?? "";
        ValidateCustomerName(name);
        var matches = workspace.Customers.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1)
            throw new WorkflowValidationException("Несколько заказчиков с таким названием. Уточните название заказчика.");
        if (matches.Length == 1) return (workspace, matches[0]);
        var customer = new Customer(Guid.NewGuid(), name);
        return (workspace with { Customers = [.. workspace.Customers, customer] }, customer);
    }

    private static void ValidateCustomerName(string name)
    {
        if (name.Length is 0 or > 255 || name.Any(char.IsControl))
            throw new WorkflowValidationException("Укажите заказчика — до 255 символов, без переносов строк.");
    }

    private static (WorkflowWorkspace Workspace, Employee Manager) ResolveManagerName(WorkflowWorkspace workspace, string? managerName,
        Guid? editedManagerId = null)
    {
        managerName = managerName?.Trim() ?? "";
        if (managerName.Length is 0 or > 255 || managerName.Any(char.IsControl))
            throw new WorkflowValidationException("Укажите менеджера — до 255 символов, без переносов строк.");
        var managers = workspace.Employees.Where(e => e.Name.Equals(managerName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (managers.Length > 1) throw new WorkflowValidationException("Несколько сотрудников с такой фамилией. Уточните имя или инициалы менеджера.");
        if (managers.SingleOrDefault() is not { } manager)
        {
            var added = new Employee(Guid.NewGuid(), managerName);
            return (workspace with { Employees = [.. workspace.Employees, added] }, added);
        }
        if (manager.Id != editedManagerId || manager.Name == managerName) return (workspace, manager);
        var corrected = manager with { Name = managerName };
        return (workspace with { Employees = workspace.Employees.Select(e => e.Id == manager.Id ? corrected : e).ToArray() }, corrected);
    }
}
