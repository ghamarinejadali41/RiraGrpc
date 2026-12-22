using System.Globalization;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Rira.Api.Data;
using Rira.Api.Grpc;
using Rira.Api.Exceptions;

namespace Rira.Api.Services;

public class PersonGrpcService(PersonDbContext db) : PersonService.PersonServiceBase
{
    public override async Task<PersonReply> Create(PersonInput request, ServerCallContext context)
    {
        var person = Validate(request);
        db.Persons.Add(person);
        await Save(context.CancellationToken);
        return Map(person);
    }

    public override async Task<PersonReply> GetById(PersonId request, ServerCallContext context) =>
        Map(await Find(request.Id, context.CancellationToken));

    public override async Task<PersonList> GetAll(Empty request, ServerCallContext context)
    {
        var persons = await db.Persons.AsNoTracking().OrderBy(p => p.Id).ToListAsync(context.CancellationToken);
        var result = new PersonList();
        result.Persons.AddRange(persons.Select(Map));
        return result;
    }

    public override async Task<PersonReply> Update(UpdatePersonRequest request, ServerCallContext context)
    {
        CheckId(request.Id);
        if (request.Person is null) throw new ValidationException(new() { ["person"] = ["اطلاعات شخص الزامی است؛ لطفاً آن را وارد کنید."] });
        var input = Validate(request.Person);
        var person = await Find(request.Id, context.CancellationToken);
        person.FirstName = input.FirstName;
        person.LastName = input.LastName;
        person.NationalCode = input.NationalCode;
        person.BirthDate = input.BirthDate;
        await Save(context.CancellationToken);
        return Map(person);
    }

    public override async Task<PersonReply> Delete(PersonId request, ServerCallContext context)
    {
        var person = await Find(request.Id, context.CancellationToken);
        db.Persons.Remove(person);
        await Save(context.CancellationToken);
        return Map(person);
    }

    private async Task<Person> Find(int id, CancellationToken cancellationToken)
    {
        CheckId(id);
        return await db.Persons.SingleOrDefaultAsync(p => p.Id == id, cancellationToken)
            ?? throw new NotFoundException();
    }

    private Task Save(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);

    private static Person Validate(PersonInput input)
    {
        var firstName = input.FirstName.Trim();
        var lastName = input.LastName.Trim();
        var errors = new Dictionary<string, string[]>();
        if (firstName.Length is 0 or > 100)
            errors["first_name"] = ["نام باید بین ۱ تا ۱۰۰ نویسه باشد؛ لطفاً آن را اصلاح کنید."];
        if (lastName.Length is 0 or > 100)
            errors["last_name"] = ["نام خانوادگی باید بین ۱ تا ۱۰۰ نویسه باشد؛ لطفاً آن را اصلاح کنید."];
        if (!IsValidNationalCode(input.NationalCode))
            errors["national_code"] = ["کد ملی واردشده معتبر نیست؛ لطفاً آن را اصلاح کنید."];
        if (!DateOnly.TryParseExact(input.BirthDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date > DateOnly.FromDateTime(DateTime.UtcNow))
            errors["birth_date"] = ["تاریخ تولد باید معتبر، به قالب YYYY-MM-DD و حداکثر تاریخ امروز باشد؛ لطفاً آن را اصلاح کنید."];
        if (errors.Count > 0) throw new ValidationException(errors);
        return new Person { FirstName = firstName, LastName = lastName, NationalCode = input.NationalCode, BirthDate = date };
    }

    private static bool IsValidNationalCode(string code)
    {
        if (code.Length != 10 || code.Any(c => c is < '0' or > '9') || code.All(c => c == code[0])) return false;
        var sum = 0;
        for (var i = 0; i < 9; i++) sum += (code[i] - '0') * (10 - i);
        var remainder = sum % 11;
        return code[9] - '0' == (remainder < 2 ? remainder : 11 - remainder);
    }

    private static void CheckId(int id) { if (id <= 0) throw new ValidationException(new() { ["id"] = ["شناسه شخص باید عددی بزرگ‌تر از صفر باشد؛ لطفاً آن را اصلاح کنید."] }); }
    private static PersonReply Map(Person p) => new() { Id = p.Id, FirstName = p.FirstName, LastName = p.LastName, NationalCode = p.NationalCode, BirthDate = p.BirthDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
}
