using System.ComponentModel.DataAnnotations;

var builder = WebApplication.CreateBuilder(args);
var configuredToken = builder.Configuration["Authentication:Token"];

if (string.IsNullOrWhiteSpace(configuredToken))
{
    throw new InvalidOperationException("Authentication token is not configured. Set Authentication:Token in appsettings.");
}

builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(
            ex,
            "Unhandled exception while processing {Method} {Path}",
            context.Request.Method,
            context.Request.Path);

        if (context.Response.HasStarted)
        {
            throw;
        }

        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new ErrorResponse("Internal server error."));
    }
});

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/openapi") || HttpMethods.IsOptions(context.Request.Method))
    {
        await next();
        return;
    }

    if (!context.Request.Headers.TryGetValue("Authorization", out var authorizationHeader))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new ErrorResponse("Unauthorized."));
        return;
    }

    const string bearerPrefix = "Bearer ";
    var headerValue = authorizationHeader.ToString();

    if (!headerValue.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new ErrorResponse("Unauthorized."));
        return;
    }

    var token = headerValue[bearerPrefix.Length..].Trim();
    if (!string.Equals(token, configuredToken, StringComparison.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new ErrorResponse("Unauthorized."));
        return;
    }

    await next();
});

app.Use(async (context, next) =>
{
    await next();

    app.Logger.LogInformation(
        "HTTP {Method} {Path} responded {StatusCode}",
        context.Request.Method,
        context.Request.Path,
        context.Response.StatusCode);
});

app.UseHttpsRedirection();

var users = new List<User>();
var nextId = 1;
var usersLock = new object();

const int DefaultPageSize = 50;
const int MaxPageSize = 200;

app.MapGet("/users", (int? page, int? pageSize) =>
    ExecuteDataLookup(() =>
    {
        var currentPage = page ?? 1;
        var currentPageSize = pageSize ?? DefaultPageSize;

        var pagingErrors = ValidatePaging(currentPage, currentPageSize);
        if (pagingErrors.Count > 0)
        {
            return Results.ValidationProblem(pagingErrors);
        }

        lock (usersLock)
        {
            var totalCount = users.Count;
            var startIndex = (currentPage - 1) * currentPageSize;

            if (startIndex >= totalCount)
            {
                return Results.Ok(new PagedUsersResponse(currentPage, currentPageSize, totalCount, []));
            }

            var itemCount = Math.Min(currentPageSize, totalCount - startIndex);
            var items = users.GetRange(startIndex, itemCount);
            return Results.Ok(new PagedUsersResponse(currentPage, currentPageSize, totalCount, items));
        }
    }));

app.MapGet("/users/{id}", (int id) =>
    ExecuteDataLookup(() =>
    {
        User? user;
        lock (usersLock)
        {
            user = users.FirstOrDefault(u => u.Id == id);
        }

        return user is null ? Results.NotFound() : Results.Ok(user);
    }));

app.MapPost("/users", (CreateUserRequest request) =>
{
    var errors = ValidateUserInput(request.Name, request.Email);
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }

    var normalizedName = request.Name!.Trim();
    var normalizedEmail = request.Email!.Trim();

    User user;
    lock (usersLock)
    {
        user = new User(nextId++, normalizedName, normalizedEmail);
        users.Add(user);
    }

    return Results.Created($"/users/{user.Id}", user);
});

app.MapPut("/users/{id}", (int id, UpdateUserRequest request) =>
{
    var errors = ValidateUserInput(request.Name, request.Email);
    if (errors.Count > 0)
    {
        return Results.ValidationProblem(errors);
    }

    var normalizedName = request.Name!.Trim();
    var normalizedEmail = request.Email!.Trim();

    return ExecuteDataLookup(() =>
    {
        lock (usersLock)
        {
            var index = users.FindIndex(u => u.Id == id);
            if (index == -1) return Results.NotFound();

            users[index] = users[index] with { Name = normalizedName, Email = normalizedEmail };
            return Results.Ok(users[index]);
        }
    });
});

app.MapDelete("/users/{id}", (int id) =>
    ExecuteDataLookup(() =>
    {
        lock (usersLock)
        {
            var user = users.FirstOrDefault(u => u.Id == id);
            if (user is null) return Results.NotFound();

            users.Remove(user);
            return Results.NoContent();
        }
    }));

app.Run();

static Dictionary<string, string[]> ValidateUserInput(string? name, string? email)
{
    var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

    if (string.IsNullOrWhiteSpace(name))
    {
        AddError(errors, "name", "Name is required.");
    }

    if (string.IsNullOrWhiteSpace(email))
    {
        AddError(errors, "email", "Email is required.");
    }
    else
    {
        var emailAttribute = new EmailAddressAttribute();
        if (!emailAttribute.IsValid(email))
        {
            AddError(errors, "email", "Email format is invalid.");
        }
    }

    return errors.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
}

static void AddError(Dictionary<string, List<string>> errors, string field, string message)
{
    if (!errors.TryGetValue(field, out var fieldErrors))
    {
        fieldErrors = new List<string>();
        errors[field] = fieldErrors;
    }

    fieldErrors.Add(message);
}

static Dictionary<string, string[]> ValidatePaging(int page, int pageSize)
{
    var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

    if (page < 1)
    {
        AddError(errors, "page", "Page must be greater than or equal to 1.");
    }

    if (pageSize < 1)
    {
        AddError(errors, "pageSize", "Page size must be greater than or equal to 1.");
    }
    else if (pageSize > MaxPageSize)
    {
        AddError(errors, "pageSize", $"Page size must be less than or equal to {MaxPageSize}.");
    }

    return errors.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
}

static IResult ExecuteDataLookup(Func<IResult> operation)
{
    try
    {
        return operation();
    }
    catch
    {
        return Results.Problem(
            title: "Data lookup failed",
            detail: "A data access error occurred while retrieving user records.",
            statusCode: StatusCodes.Status500InternalServerError);
    }
}

record User(int Id, string Name, string Email);
record PagedUsersResponse(int Page, int PageSize, int TotalCount, IReadOnlyList<User> Items);
record ErrorResponse(string Error);
record CreateUserRequest(string? Name, string? Email);
record UpdateUserRequest(string? Name, string? Email);
