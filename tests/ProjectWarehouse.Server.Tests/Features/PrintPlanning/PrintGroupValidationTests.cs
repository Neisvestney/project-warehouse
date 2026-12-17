using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.DependencyInjection;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintGroupValidationTests
{
    [Fact]
    public void MvcValidatesGroupRequestsAndNestedStarts()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        using var provider = services.BuildServiceProvider();
        var validator = provider.GetRequiredService<IObjectModelValidator>();
        var id = Guid.NewGuid();
        var item = new StartPrintRunGroupItem(id, new StartPrintRunRequest(id, null));

        Assert.True(IsValid(new ConfirmPrintRunGroupRequest(id, "visit", [id])));
        Assert.True(IsValid(new StartPrintRunGroupRequest(id, "visit", [item])));
        Assert.False(IsValid(new ConfirmPrintRunGroupRequest(id, "visit", [])));
        Assert.False(IsValid(new ConfirmPrintRunGroupRequest(id, " ", [id])));
        Assert.False(IsValid(new StartPrintRunGroupRequest(id, "visit", [])));
        Assert.False(IsValid(new StartPrintRunGroupRequest(id, "visit", [item with { Request = null! }])));

        bool IsValid(object request)
        {
            var context = new ActionContext { HttpContext = new DefaultHttpContext { RequestServices = provider } };
            validator.Validate(context, null, "", request);
            return context.ModelState.IsValid;
        }
    }
}
