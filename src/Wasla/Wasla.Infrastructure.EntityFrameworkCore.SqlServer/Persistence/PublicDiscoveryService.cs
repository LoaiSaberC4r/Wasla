using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Doctors;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Domain.Common;
using Wasla.Domain.Doctors;
using Wasla.Domain.Practices;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class PublicDiscoveryService(
    WaslaDbContext dbContext,
    IDateTimeProvider clock,
    IPracticeReservationOccupancyReader occupancyReader) : IPublicDiscoveryService
{
    public async Task<PagedResponse<PublicDoctorSearchItemResponse>> SearchDoctorsAsync(
        SearchPublicDoctorsQuery request,
        CancellationToken cancellationToken)
    {
        var nowUtc = EnsureUtc(clock.UtcNow);
        var query = EligibleDoctorQuery(nowUtc);
        var searchText = request.SearchText?.Trim();
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var normalizedArabic = DoctorNameNormalizer.NormalizeArabic(searchText);
            var normalizedEnglish = DoctorNameNormalizer.NormalizeEnglish(searchText);
            if (normalizedArabic.Length == 0)
            {
                query = query.Where(doctor => doctor.NormalizedNameEn != null &&
                    doctor.NormalizedNameEn.Contains(normalizedEnglish));
            }
            else
            {
                query = query.Where(doctor =>
                    doctor.NormalizedNameAr.Contains(normalizedArabic) ||
                    doctor.NormalizedNameEn != null && doctor.NormalizedNameEn.Contains(normalizedEnglish));
            }
        }

        if (request.SpecializationId.HasValue)
        {
            var specializationId = request.SpecializationId.Value;
            query = query.Where(doctor =>
                dbContext.DoctorSpecializations.Any(item =>
                    item.DoctorId == doctor.Id && item.MedicalSpecializationId == specializationId) &&
                dbContext.MedicalSpecializations.Any(item => item.Id == specializationId && item.IsActive));
        }

        if (request.GovernorateId.HasValue || request.CityId.HasValue || request.AreaId.HasValue)
        {
            query = query.Where(doctor => dbContext.PubliclyCoveredPractices(nowUtc).Any(practice =>
                practice.DoctorId == doctor.Id && practice.IsActive &&
                (!request.GovernorateId.HasValue || practice.GovernorateId == request.GovernorateId.Value) &&
                (!request.CityId.HasValue || practice.CityId == request.CityId.Value) &&
                (!request.AreaId.HasValue || practice.AreaId == request.AreaId.Value)));
        }

        var totalCount = await query.LongCountAsync(cancellationToken);
        if (totalCount == 0)
        {
            return new PagedResponse<PublicDoctorSearchItemResponse>(
                [], 0, request.PageNumber, request.PageSize);
        }

        var rankedQuery = query.Select(doctor => new
        {
            DoctorId = doctor.Id,
            PopularityScore = dbContext.PublicDoctorSearchRanks
                .Where(rank => rank.DoctorId == doctor.Id)
                .Select(rank => (long?)rank.PopularityScore)
                .FirstOrDefault() ?? 0L,
            NextAvailableSlotUtc = dbContext.PublicPracticeAvailabilitySlots
                .Where(slot =>
                    slot.DoctorId == doctor.Id &&
                    slot.IsAvailable &&
                    slot.VisibleFromUtc <= nowUtc &&
                    slot.SlotStartUtc > nowUtc)
                .Where(slot => dbContext.PubliclyCoveredPractices(nowUtc).Any(practice =>
                    practice.Id == slot.DoctorPracticeId && practice.IsActive))
                .Where(slot => dbContext.DoctorPracticeConfigurations.Any(configuration =>
                    configuration.DoctorPracticeId == slot.DoctorPracticeId &&
                    configuration.AllowOnlineBooking))
                .Where(slot => dbContext.DoctorPracticeSegmentVisitTypePrices.Any(price =>
                    price.DoctorPracticeId == slot.DoctorPracticeId &&
                    dbContext.DoctorPracticeSegments.Any(segment =>
                        segment.Id == price.SegmentId &&
                        segment.DoctorPracticeId == price.DoctorPracticeId &&
                        segment.IsDefault &&
                        segment.IsActive) &&
                    dbContext.DoctorPracticeVisitTypes.Any(visitType =>
                        visitType.Id == price.VisitTypeId &&
                        visitType.DoctorPracticeId == price.DoctorPracticeId &&
                        visitType.Type == DoctorPracticeVisitTypeCode.NewConsultation &&
                        visitType.IsActive)))
                .Select(slot => (DateTime?)slot.SlotStartUtc)
                .Min()
        });

        var pageDoctorIds = await rankedQuery
            .OrderByDescending(item => item.PopularityScore)
            .ThenBy(item => item.NextAvailableSlotUtc == null)
            .ThenBy(item => item.NextAvailableSlotUtc)
            .ThenBy(item => item.DoctorId)
            .Skip((request.PageNumber - 1) * request.PageSize)
            .Take(request.PageSize)
            .Select(item => item.DoctorId)
            .ToArrayAsync(cancellationToken);
        if (pageDoctorIds.Length == 0)
        {
            return new PagedResponse<PublicDoctorSearchItemResponse>(
                [], totalCount, request.PageNumber, request.PageSize);
        }

        var catalog = await LoadCatalogAsync(pageDoctorIds, nowUtc, includeBio: false, cancellationToken);
        var occupancy = await ReadOccupancyAsync(catalog.Practices.Select(item => item.Id), catalog.NowUtc, cancellationToken);
        var items = pageDoctorIds.Select(doctorId =>
        {
            var doctor = catalog.Doctors[doctorId];
            var practices = BuildPractices(catalog, doctorId, request, occupancy);
            return new PublicDoctorSearchItemResponse(
                doctor.Id,
                doctor.ProfileImageMediaKey is null ? null : DoctorProfileImageUrl(doctor.Id),
                doctor.NameAr,
                doctor.NameEn,
                catalog.Specializations.GetValueOrDefault(doctorId, []).ToArray(),
                practices.OrderByDescending(practice => practice.MatchesLocation)
                    .ThenBy(practice => practice.Response.NameAr)
                    .ThenBy(practice => practice.Response.PracticeId)
                    .Select(practice => practice.Response)
                    .ToArray());
        })
        .ToArray();

        return new PagedResponse<PublicDoctorSearchItemResponse>(
            items, totalCount, request.PageNumber, request.PageSize);
    }

    public async Task<PublicDoctorDetailsResponse?> GetDoctorAsync(
        Guid doctorId,
        CancellationToken cancellationToken)
    {
        var nowUtc = EnsureUtc(clock.UtcNow);
        if (!await EligibleDoctorQuery(nowUtc).AnyAsync(item => item.Id == doctorId, cancellationToken))
        {
            return null;
        }

        var catalog = await LoadCatalogAsync([doctorId], nowUtc, includeBio: true, cancellationToken);
        var qualifications = await dbContext.DoctorQualifications.AsNoTracking()
            .Where(item => item.DoctorId == doctorId)
            .OrderBy(item => item.DisplayOrder).ThenBy(item => item.Id)
            .Select(item => new PublicDoctorQualificationResponse(item.Id, item.NameAr, item.NameEn, item.DisplayOrder))
            .ToArrayAsync(cancellationToken);
        var occupancy = await ReadOccupancyAsync(catalog.Practices.Select(item => item.Id), catalog.NowUtc, cancellationToken);
        var doctor = catalog.Doctors[doctorId];
        var practices = BuildPractices(catalog, doctorId, null, occupancy)
            .OrderBy(item => item.Response.NameAr)
            .ThenBy(item => item.Response.PracticeId)
            .Select(item => item.Response)
            .ToArray();
        return new PublicDoctorDetailsResponse(
            doctor.Id,
            doctor.ProfileImageMediaKey is null ? null : DoctorProfileImageUrl(doctor.Id),
            doctor.NameAr,
            doctor.NameEn,
            catalog.Specializations.GetValueOrDefault(doctorId, []).ToArray(),
            doctor.Bio,
            qualifications,
            practices);
    }

    public async Task<IReadOnlyList<PublicSpecializationResponse>> ListSpecializationsAsync(
        CancellationToken cancellationToken)
        => await dbContext.MedicalSpecializations.AsNoTracking()
            .Where(item => item.IsActive)
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.NameAr)
            .Select(item => new PublicSpecializationResponse(item.Id, item.NameAr, item.NameEn))
            .ToListAsync(cancellationToken);

    public async Task<Result<IReadOnlyList<PublicAvailableDateResponse>>> GetAvailableDatesAsync(
        Guid practiceId,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadPracticeAsync(practiceId, cancellationToken);
        if (snapshot is null)
        {
            return Result<IReadOnlyList<PublicAvailableDateResponse>>.Fail(
                PublicDiscoveryErrors.PracticeNotFound);
        }

        if (!HasBaseBookingRequirements(snapshot))
        {
            return Result<IReadOnlyList<PublicAvailableDateResponse>>.Ok([]);
        }

        var (today, throughDate, _) = LocalWindow(snapshot.Configuration!.TimeZoneId);
        var occupancy = await occupancyReader.ReadAsync(
            [practiceId], today, throughDate, cancellationToken);
        var dates = Enumerable.Range(0, PublicDiscoveryPolicy.PublicBookingHorizonDays)
            .Select(offset => today.AddDays(offset))
            .Where(date => AvailableSlots(snapshot, date, occupancy).Length > 0)
            .Select(date => new PublicAvailableDateResponse(date, true))
            .ToArray();
        return Result<IReadOnlyList<PublicAvailableDateResponse>>.Ok(dates);
    }

    public async Task<Result<IReadOnlyList<PublicAvailableSlotResponse>>> GetAvailableSlotsAsync(
        Guid practiceId,
        DateOnly requestedDate,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadPracticeAsync(practiceId, cancellationToken);
        if (snapshot is null)
        {
            return Result<IReadOnlyList<PublicAvailableSlotResponse>>.Fail(
                PublicDiscoveryErrors.PracticeNotFound);
        }

        if (!HasBaseBookingRequirements(snapshot))
        {
            return Result<IReadOnlyList<PublicAvailableSlotResponse>>.Fail(
                PublicDiscoveryErrors.PracticeNotBookable);
        }

        var window = LocalWindow(snapshot.Configuration!.TimeZoneId);
        if (requestedDate < window.Today || requestedDate > window.ThroughDate)
        {
            return Result<IReadOnlyList<PublicAvailableSlotResponse>>.Fail(
                PublicDiscoveryErrors.DateOutsideHorizon);
        }

        var occupancy = await occupancyReader.ReadAsync(
            [practiceId], requestedDate, requestedDate, cancellationToken);
        return Result<IReadOnlyList<PublicAvailableSlotResponse>>.Ok(
            AvailableSlots(snapshot, requestedDate, occupancy)
                .Select(time => new PublicAvailableSlotResponse(requestedDate, time))
                .ToArray());
    }

    public async Task<Result<PublicBookingOptionsResponse>> GetBookingOptionsAsync(
        Guid practiceId,
        DateOnly requestedDate,
        TimeOnly requestedTime,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadPracticeAsync(practiceId, cancellationToken);
        if (snapshot is null)
        {
            return Result<PublicBookingOptionsResponse>.Fail(PublicDiscoveryErrors.PracticeNotFound);
        }

        if (!HasBaseBookingRequirements(snapshot))
        {
            return Result<PublicBookingOptionsResponse>.Fail(PublicDiscoveryErrors.PracticeNotBookable);
        }

        var window = LocalWindow(snapshot.Configuration!.TimeZoneId);
        if (requestedDate < window.Today || requestedDate > window.ThroughDate)
        {
            return Result<PublicBookingOptionsResponse>.Fail(PublicDiscoveryErrors.DateOutsideHorizon);
        }

        var occupancy = await occupancyReader.ReadAsync(
            [practiceId], requestedDate, requestedDate, cancellationToken);
        if (!AvailableSlots(snapshot, requestedDate, occupancy).Contains(requestedTime))
        {
            return Result<PublicBookingOptionsResponse>.Fail(PublicDiscoveryErrors.SlotUnavailable);
        }

        var dayOccupancy = occupancy.GetValueOrDefault((practiceId, requestedDate), PracticeOccupancySnapshot.Empty);
        var slotCount = DoctorPracticeAvailabilityCalculator.CalculateAvailableSlotStarts(
            requestedDate, snapshot.Periods, snapshot.Exceptions).Count;
        var effectiveCapacity = snapshot.Configuration.EffectiveDailyCapacity(slotCount);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(snapshot.Configuration.TimeZoneId);
        var now = new DateTimeOffset(EnsureUtc(clock.UtcNow));
        var effectivePeriods = DoctorPracticeAvailabilityCalculator.GetEffectiveWorkingPeriods(
            requestedDate, snapshot.Periods, snapshot.Exceptions);
        var activeSegments = snapshot.Segments.Where(item => item.IsActive).ToArray();
        var protectedCapacity = activeSegments
            .Where(item => !item.IsDefault)
            .Sum(item => item.ProtectedCapacity(
                dayOccupancy.SegmentReservationCounts.GetValueOrDefault(item.Id),
                requestedDate,
                effectivePeriods,
                now,
                timeZone, snapshot.AdvancedScheduling));
        var generalRemaining = Math.Max(
            0, effectiveCapacity - dayOccupancy.TotalReservations - protectedCapacity);

        var visitTypes = snapshot.VisitTypes
            .Where(item => item.IsActive && item.Type != DoctorPracticeVisitTypeCode.FollowUp)
            .OrderBy(item => item.Type)
            .Select(visitType => new PublicBookingVisitTypeResponse(
                visitType.Id,
                visitType.NameAr,
                visitType.NameEn,
                activeSegments
                    .Where(segment => SegmentCanBook(
                        segment,
                        dayOccupancy,
                        requestedDate,
                        effectivePeriods,
                        now,
                        timeZone,
                        generalRemaining,
                        snapshot.AdvancedScheduling))
                    .Select(segment => new
                    {
                        Segment = segment,
                        Price = snapshot.Prices.SingleOrDefault(price =>
                            price.SegmentId == segment.Id && price.VisitTypeId == visitType.Id)
                    })
                    .Where(item => item.Price is not null)
                    .OrderByDescending(item => item.Segment.IsDefault)
                    .ThenByDescending(item => item.Segment.EffectivePriority(snapshot.AdvancedScheduling))
                    .ThenBy(item => item.Segment.NameAr)
                    .Select(item => new PublicBookingSegmentResponse(
                        item.Segment.Id,
                        item.Segment.NameAr,
                        item.Segment.NameEn,
                        item.Price!.Price,
                        item.Segment.IsDefault))
                    .ToArray()))
            .Where(item => item.Segments.Count > 0)
            .ToArray();

        return Result<PublicBookingOptionsResponse>.Ok(new PublicBookingOptionsResponse(
            practiceId, requestedDate, requestedTime, visitTypes));
    }

    public Task<string?> GetDoctorProfileImageKeyAsync(
        Guid doctorId,
        CancellationToken cancellationToken)
        => EligibleDoctorQuery(clock.UtcNow)
            .Where(item => item.Id == doctorId)
            .Select(item => item.ProfileImageMediaKey)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<string?> GetPracticeLogoKeyAsync(
        Guid practiceId,
        CancellationToken cancellationToken)
        => (from practice in dbContext.PubliclyCoveredPractices(clock.UtcNow)
            join doctor in dbContext.Doctors.AsNoTracking() on practice.DoctorId equals doctor.Id
            join user in dbContext.ApplicationUsers.AsNoTracking() on doctor.ApplicationUserId equals user.Id
            join branding in dbContext.DoctorPracticeBrandings.AsNoTracking()
                on practice.Id equals branding.DoctorPracticeId
            where practice.Id == practiceId && practice.IsActive &&
                  doctor.ApprovalStatus == DoctorApprovalStatus.Approved && user.IsActive
            select branding.LogoMediaKey).SingleOrDefaultAsync(cancellationToken);

    private IQueryable<Doctor> EligibleDoctorQuery(DateTime now)
        => from doctor in dbContext.Doctors.AsNoTracking()
           join user in dbContext.ApplicationUsers.AsNoTracking()
               on doctor.ApplicationUserId equals user.Id
           where doctor.ApprovalStatus == DoctorApprovalStatus.Approved && user.IsActive &&
                 dbContext.PubliclyCoveredPractices(now).Any(practice =>
                     practice.DoctorId == doctor.Id && practice.IsActive && dbContext.DoctorPracticeConfigurations.Any(c => c.DoctorPracticeId == practice.Id && c.AllowOnlineBooking))
           select doctor;

    private async Task<PublicCatalog> LoadCatalogAsync(
        IReadOnlyCollection<Guid> doctorIds,
        DateTime now,
        bool includeBio,
        CancellationToken cancellationToken)
    {
        var doctorQuery = dbContext.Doctors.AsNoTracking().Where(item => doctorIds.Contains(item.Id));
        var doctors = await (includeBio
            ? doctorQuery.Select(item => new PublicDoctorRecord(item.Id, item.NameAr, item.NameEn, item.ProfileImageMediaKey, item.Bio))
            : doctorQuery.Select(item => new PublicDoctorRecord(item.Id, item.NameAr, item.NameEn, item.ProfileImageMediaKey, null)))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var advanced = dbContext.PracticesWithAdvancedScheduling(now);
        var practices = await (from practice in dbContext.PubliclyCoveredPractices(now)
            join governorate in dbContext.Governorates.AsNoTracking()
                on practice.GovernorateId equals governorate.Id
            join city in dbContext.Cities.AsNoTracking() on practice.CityId equals city.Id
            join area in dbContext.Areas.AsNoTracking() on practice.AreaId equals area.Id
            where doctorIds.Contains(practice.DoctorId) && practice.IsActive
            select new PracticeRecord(
                practice.Id,
                practice.DoctorId,
                practice.NameAr,
                practice.NameEn,
                practice.GovernorateId,
                governorate.NameAr,
                governorate.NameEn,
                practice.CityId,
                city.NameAr,
                city.NameEn,
                practice.AreaId,
                area.NameAr,
                area.NameEn,
                practice.DetailedAddress,
                practice.Latitude,
                practice.Longitude,
                advanced.Contains(practice.Id))).ToListAsync(cancellationToken);
        var practiceIds = practices.Select(item => item.Id).ToArray();
        var configurations = await dbContext.DoctorPracticeConfigurations.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId))
            .Select(item => new SearchConfiguration(item.DoctorPracticeId, item.TimeZoneId, item.AllowOnlineBooking, item.MaximumDailyPatients))
            .ToDictionaryAsync(item => item.PracticeId, cancellationToken);
        var logos = await dbContext.DoctorPracticeBrandings.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId) && item.LogoMediaKey != null)
            .Select(item => item.DoctorPracticeId).ToArrayAsync(cancellationToken);
        var bookable = configurations.Values.Where(item => item.AllowOnlineBooking).Select(item => item.PracticeId).ToArray();
        var advancedPractices = practices.Where(item => item.AdvancedScheduling).Select(item => item.Id).ToArray();
        var periods = await dbContext.DoctorPracticeSchedulePeriods.AsNoTracking().Where(item => bookable.Contains(item.DoctorPracticeId))
            .Select(item => new { item.DoctorPracticeId, Value = new RecurringPracticePeriod(item.DayOfWeek,
                new PracticeWorkingPeriod(item.StartTime, item.EndTime, item.SlotDurationMinutes)) }).ToListAsync(cancellationToken);
        var utcToday = DateOnly.FromDateTime(now);
        var firstPossibleDate = utcToday.AddDays(-1);
        var lastPossibleDate = utcToday.AddDays(PublicDiscoveryPolicy.PublicBookingHorizonDays);
        var exceptions = await dbContext.DoctorPracticeScheduleExceptions.AsNoTracking()
            .Where(item => bookable.Contains(item.DoctorPracticeId) && item.Date >= firstPossibleDate && item.Date <= lastPossibleDate)
            .Select(item => new { item.DoctorPracticeId, Value = new PracticeScheduleOverride(item.Date, item.Type,
                item.StartTime, item.EndTime, item.SlotDurationMinutes) }).ToListAsync(cancellationToken);
        var segments = await dbContext.DoctorPracticeSegments.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId) && item.IsActive &&
                (item.IsDefault || bookable.Contains(item.DoctorPracticeId) && advancedPractices.Contains(item.DoctorPracticeId) &&
                    item.ReservedDailyQuota != null))
            .Select(item => new SearchSegment(item.DoctorPracticeId, item.Id, item.IsDefault, item.ReservedDailyQuota,
                item.QuotaReleaseBeforeMinutes)).ToListAsync(cancellationToken);
        var visitTypes = await dbContext.DoctorPracticeVisitTypes.AsNoTracking()
            .Where(item => practiceIds.Contains(item.DoctorPracticeId) && item.IsActive && item.Type != DoctorPracticeVisitTypeCode.FollowUp)
            .Select(item => new { item.DoctorPracticeId, Value = new SearchVisitType(item.Id, item.Type) }).ToListAsync(cancellationToken);
        var segmentIds = segments.Select(segment => segment.Id).ToArray();
        var visitTypeIds = visitTypes.Select(visit => visit.Value.Id).ToArray();
        var prices = await dbContext.DoctorPracticeSegmentVisitTypePrices.AsNoTracking()
            .Where(item => EF.Parameter(segmentIds).Contains(item.SegmentId) && EF.Parameter(visitTypeIds).Contains(item.VisitTypeId))
            .Select(item => new { item.DoctorPracticeId, Value = new SearchPrice(item.SegmentId, item.VisitTypeId, item.Price) })
            .ToListAsync(cancellationToken);
        var specializations = await (from selected in dbContext.DoctorSpecializations.AsNoTracking()
            join specialization in dbContext.MedicalSpecializations.AsNoTracking()
                on selected.MedicalSpecializationId equals specialization.Id
            where doctorIds.Contains(selected.DoctorId) && specialization.IsActive
            orderby selected.IsPrimary descending, specialization.SortOrder, specialization.NameAr
            select new
            {
                selected.DoctorId,
                Response = new PublicDoctorSpecializationResponse(
                    specialization.Id,
                    specialization.NameAr,
                    specialization.NameEn,
                    selected.IsPrimary)
            }).ToListAsync(cancellationToken);
        return new PublicCatalog(
            doctors,
            practices,
            configurations,
            logos.ToHashSet(),
            periods.ToLookup(item => item.DoctorPracticeId, item => item.Value),
            exceptions.ToLookup(item => item.DoctorPracticeId, item => item.Value),
            segments.ToLookup(item => item.PracticeId),
            visitTypes.ToLookup(item => item.DoctorPracticeId, item => item.Value),
            prices.ToLookup(item => item.DoctorPracticeId, item => item.Value),
            now,
            specializations.GroupBy(item => item.DoctorId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<PublicDoctorSpecializationResponse>)group.Select(item => item.Response).ToArray()));
    }

    private async Task<PracticeSnapshot?> LoadPracticeAsync(
        Guid practiceId,
        CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var advanced = dbContext.PracticesWithAdvancedScheduling(now);
        var eligible = await (from practice in dbContext.PubliclyCoveredPractices(now)
            join doctor in dbContext.Doctors.AsNoTracking() on practice.DoctorId equals doctor.Id
            join user in dbContext.ApplicationUsers.AsNoTracking() on doctor.ApplicationUserId equals user.Id
            where practice.Id == practiceId && practice.IsActive &&
                  doctor.ApprovalStatus == DoctorApprovalStatus.Approved && user.IsActive
            select new { Advanced = advanced.Contains(practice.Id) }).SingleOrDefaultAsync(cancellationToken);
        if (eligible is null)
        {
            return null;
        }

        var configuration = await dbContext.DoctorPracticeConfigurations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.DoctorPracticeId == practiceId, cancellationToken);
        var periods = await dbContext.DoctorPracticeSchedulePeriods.AsNoTracking()
            .Where(item => item.DoctorPracticeId == practiceId).ToListAsync(cancellationToken);
        var exceptions = await dbContext.DoctorPracticeScheduleExceptions.AsNoTracking()
            .Where(item => item.DoctorPracticeId == practiceId).ToListAsync(cancellationToken);
        var segments = await dbContext.DoctorPracticeSegments.AsNoTracking()
            .Where(item => item.DoctorPracticeId == practiceId).ToListAsync(cancellationToken);
        var visitTypes = await dbContext.DoctorPracticeVisitTypes.AsNoTracking()
            .Where(item => item.DoctorPracticeId == practiceId).ToListAsync(cancellationToken);
        var prices = await dbContext.DoctorPracticeSegmentVisitTypePrices.AsNoTracking()
            .Where(item => item.DoctorPracticeId == practiceId).ToListAsync(cancellationToken);
        return new PracticeSnapshot(practiceId, configuration, periods, exceptions, segments, visitTypes, prices, eligible.Advanced);
    }

    private static BuiltPractice[] BuildPractices(
        PublicCatalog catalog,
        Guid doctorId,
        SearchPublicDoctorsQuery? request,
        IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot> occupancy)
        => catalog.Practices.Where(item => item.DoctorId == doctorId).Select(practice =>
        {
            catalog.Configurations.TryGetValue(practice.Id, out var configuration);
            var price = PublicSearchPrice(catalog.Segments[practice.Id], catalog.VisitTypes[practice.Id], catalog.Prices[practice.Id]);
            var (next, disabledReason) = NextAvailability(catalog, practice, configuration, price, occupancy);
            var response = new PublicPracticeResponse(
                practice.Id,
                practice.NameAr,
                practice.NameEn,
                catalog.LogoPractices.Contains(practice.Id) ? PracticeLogoUrl(practice.Id) : null,
                new PublicLocationResponse(practice.GovernorateId, practice.GovernorateNameAr, practice.GovernorateNameEn),
                new PublicLocationResponse(practice.CityId, practice.CityNameAr, practice.CityNameEn),
                new PublicLocationResponse(practice.AreaId, practice.AreaNameAr, practice.AreaNameEn),
                practice.Address,
                practice.Latitude,
                practice.Longitude,
                price,
                next?.Date,
                next?.Time,
                next?.IsToday == true,
                next is not null,
                configuration?.AllowOnlineBooking == true,
                disabledReason);
            var matches = request is null ||
                (!request.GovernorateId.HasValue || practice.GovernorateId == request.GovernorateId.Value) &&
                (!request.CityId.HasValue || practice.CityId == request.CityId.Value) &&
                (!request.AreaId.HasValue || practice.AreaId == request.AreaId.Value);
            return new BuiltPractice(response, next?.Utc, matches);
        }).ToArray();

    private static (NextSlot? Slot, string? DisabledReason) NextAvailability(
        PublicCatalog catalog, PracticeRecord practice, SearchConfiguration? config,
        decimal? price,
        IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot> occupancy)
    {
        if (config?.AllowOnlineBooking != true) return (null, "OnlineBookingDisabled");
        if (!price.HasValue) return (null, "NoPricing");

        var now = new DateTimeOffset(catalog.NowUtc);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(config.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        var periods = catalog.Periods[practice.Id].ToLookup(period => period.DayOfWeek);
        var exceptions = catalog.Exceptions[practice.Id].ToLookup(item => item.Date);
        var segments = catalog.Segments[practice.Id].ToArray();
        var visitTypes = catalog.VisitTypes[practice.Id].Select(visit => visit.Id).ToHashSet();
        var pricedSegments = catalog.Prices[practice.Id].Where(priceRow => visitTypes.Contains(priceRow.VisitTypeId))
            .Select(priceRow => priceRow.SegmentId).ToHashSet();
        var regularSlots = new Dictionary<DayOfWeek, IReadOnlyList<TimeOnly>>();
        var hasSchedule = false;
        for (var offset = 0; offset < PublicDiscoveryPolicy.PublicBookingHorizonDays; offset++)
        {
            var date = today.AddDays(offset);
            var dayPeriods = periods[date.DayOfWeek];
            var dayExceptions = exceptions[date];
            IReadOnlyList<TimeOnly> generated;
            if (dayExceptions.Any())
                generated = DoctorPracticeAvailabilityCalculator.CalculateAvailableSlotStarts(date, dayPeriods, dayExceptions);
            else if (!regularSlots.TryGetValue(date.DayOfWeek, out generated!))
            {
                generated = DoctorPracticeAvailabilityCalculator.CalculateAvailableSlotStarts(date, dayPeriods, dayExceptions);
                regularSlots.Add(date.DayOfWeek, generated);
            }
            if (generated.Count == 0) continue;
            hasSchedule = true;
            var day = occupancy.GetValueOrDefault((practice.Id, date), PracticeOccupancySnapshot.Empty);
            var remaining = Math.Min(generated.Count, config.MaximumDailyPatients ?? generated.Count) - day.TotalReservations;
            if (remaining <= 0) continue;
            if (practice.AdvancedScheduling && segments.Any(segment => segment.ReservedDailyQuota.HasValue))
            {
                var effective = DoctorPracticeAvailabilityCalculator.GetEffectiveWorkingPeriods(date, dayPeriods, dayExceptions);
                var protectedSlots = segments.Select(segment => (Segment: segment, Slots: DoctorPracticeSegment.ProtectedCapacity(
                    true, segment.ReservedDailyQuota, segment.QuotaReleaseBeforeMinutes,
                    day.SegmentReservationCounts.GetValueOrDefault(segment.Id), date, effective, now, timeZone))).ToArray();
                if (remaining <= protectedSlots.Where(item => !item.Segment.IsDefault).Sum(item => item.Slots) &&
                    !protectedSlots.Any(item => item.Slots > 0 && pricedSegments.Contains(item.Segment.Id))) continue;
            }

            var first = generated.Where(time => (date != today || time > localTime) && !day.OccupiedSlots.Contains(time))
                .Select(time => (TimeOnly?)time).FirstOrDefault();
            if (first is not { } time) continue;
            var localDateTime = date.ToDateTime(time, DateTimeKind.Unspecified);
            return (new NextSlot(
                date,
                time,
                date == today,
                new DateTimeOffset(localDateTime, timeZone.GetUtcOffset(localDateTime)).ToUniversalTime()), null);
        }

        return (null, hasSchedule ? "NoAvailableCapacity" : "NoAvailableSchedule");
    }

    private TimeOnly[] AvailableSlots(
        PracticeSnapshot snapshot,
        DateOnly date,
        IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot> occupancy)
    {
        if (!HasBaseBookingRequirements(snapshot))
        {
            return [];
        }

        var (today, throughDate, timeZone) = LocalWindow(snapshot.Configuration!.TimeZoneId);
        if (date < today || date > throughDate)
        {
            return [];
        }

        var generated = DoctorPracticeAvailabilityCalculator.CalculateAvailableSlotStarts(
            date, snapshot.Periods, snapshot.Exceptions);
        return FilterSlots(snapshot, date, occupancy, generated, today, timeZone, new DateTimeOffset(EnsureUtc(clock.UtcNow)));
    }

    private static TimeOnly[] FilterSlots(PracticeSnapshot snapshot, DateOnly date,
        IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot> occupancy,
        IReadOnlyList<TimeOnly> generated, DateOnly today, TimeZoneInfo timeZone, DateTimeOffset now)
    {
        var dayOccupancy = occupancy.GetValueOrDefault(
            (snapshot.PracticeId, date), PracticeOccupancySnapshot.Empty);
        var remainingDailyCapacity = Math.Max(
            0,
            snapshot.Configuration!.EffectiveDailyCapacity(generated.Count) - dayOccupancy.TotalReservations);
        if (remainingDailyCapacity == 0)
        {
            return [];
        }

        if (snapshot.AdvancedScheduling)
        {
            var periods = DoctorPracticeAvailabilityCalculator.GetEffectiveWorkingPeriods(date, snapshot.Periods, snapshot.Exceptions);
            var protectedUnused = snapshot.Segments.Where(s => !s.IsDefault).Sum(s =>
                s.ProtectedCapacity(dayOccupancy.SegmentReservationCounts.GetValueOrDefault(s.Id), date, periods, now, timeZone));
            if (remainingDailyCapacity <= protectedUnused)
            {
                var consultation = snapshot.VisitTypes.Where(v => v.IsActive && v.Type != DoctorPracticeVisitTypeCode.FollowUp).Select(v => v.Id).ToHashSet();
                var priced = snapshot.Prices.Where(p => consultation.Contains(p.VisitTypeId)).Select(p => p.SegmentId).ToHashSet();
                if (!snapshot.Segments.Any(s => priced.Contains(s.Id) && SegmentCanBook(s, dayOccupancy, date, periods, now, timeZone, 0, true)))
                    return [];
            }
        }
        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        var localTime = TimeOnly.FromDateTime(localNow.DateTime);
        return generated
            .Where(time => date != today || time > localTime)
            .Where(time => !dayOccupancy.OccupiedSlots.Contains(time))
            .ToArray();
    }

    private static bool HasBaseBookingRequirements(PracticeSnapshot snapshot)
        => snapshot.Configuration?.AllowOnlineBooking == true &&
           PublicSearchPrice(snapshot).HasValue;

    private static decimal? PublicSearchPrice(IEnumerable<SearchSegment> segments, IEnumerable<SearchVisitType> visits,
        IEnumerable<SearchPrice> prices)
    {
        var normal = segments.SingleOrDefault(segment => segment.IsDefault);
        var consultation = visits.SingleOrDefault(visit => visit.Type == DoctorPracticeVisitTypeCode.NewConsultation);
        return normal is null || consultation is null ? null :
            prices.SingleOrDefault(price => price.SegmentId == normal.Id && price.VisitTypeId == consultation.Id)?.Price;
    }

    private static decimal? PublicSearchPrice(PracticeSnapshot snapshot)
    {
        var normal = snapshot.Segments.SingleOrDefault(item => item.IsDefault && item.IsActive);
        var consultation = snapshot.VisitTypes.SingleOrDefault(item =>
            item.Type == DoctorPracticeVisitTypeCode.NewConsultation && item.IsActive);
        if (normal is null || consultation is null)
        {
            return null;
        }

        return snapshot.Prices.SingleOrDefault(item =>
            item.SegmentId == normal.Id && item.VisitTypeId == consultation.Id)?.Price;
    }

    private static bool SegmentCanBook(
        DoctorPracticeSegment segment,
        PracticeOccupancySnapshot occupancy,
        DateOnly date,
        IReadOnlyCollection<PracticeWorkingPeriod> effectivePeriods,
        DateTimeOffset now,
        TimeZoneInfo timeZone,
        int generalRemaining,
        bool advancedScheduling)
    {
        if (advancedScheduling && segment.ReservedDailyQuota.HasValue)
        {
            var consumed = occupancy.SegmentReservationCounts.GetValueOrDefault(segment.Id);
            if (segment.ProtectedCapacity(consumed, date, effectivePeriods, now, timeZone) > 0)
            {
                return true;
            }
        }

        return generalRemaining > 0;
    }

    private async Task<IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot>> ReadOccupancyAsync(
        IEnumerable<Guid> practiceIds, DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var ids = practiceIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<(Guid, DateOnly), PracticeOccupancySnapshot>();
        }

        var utcToday = DateOnly.FromDateTime(nowUtc);
        return await occupancyReader.ReadAsync(
            ids,
            utcToday.AddDays(-1),
            utcToday.AddDays(PublicDiscoveryPolicy.PublicBookingHorizonDays + 1),
            cancellationToken);
    }

    private (DateOnly Today, DateOnly ThroughDate, TimeZoneInfo TimeZone) LocalWindow(string timeZoneId)
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(new DateTimeOffset(EnsureUtc(clock.UtcNow)), timeZone);
        var today = DateOnly.FromDateTime(localNow.DateTime);
        return (today, today.AddDays(PublicDiscoveryPolicy.PublicBookingHorizonDays - 1), timeZone);
    }

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private static string DoctorProfileImageUrl(Guid doctorId)
        => $"/api/v1/public/doctors/{doctorId:D}/profile-image";

    private static string PracticeLogoUrl(Guid practiceId)
        => $"/api/v1/public/practices/{practiceId:D}/logo";

    private sealed record PracticeRecord(
        Guid Id,
        Guid DoctorId,
        string NameAr,
        string? NameEn,
        int GovernorateId,
        string GovernorateNameAr,
        string? GovernorateNameEn,
        int CityId,
        string CityNameAr,
        string? CityNameEn,
        int AreaId,
        string AreaNameAr,
        string? AreaNameEn,
        string Address,
        decimal Latitude,
        decimal Longitude,
        bool AdvancedScheduling);

    private sealed record PracticeSnapshot(
        Guid PracticeId,
        DoctorPracticeConfiguration? Configuration,
        IReadOnlyList<DoctorPracticeSchedulePeriod> Periods,
        IReadOnlyList<DoctorPracticeScheduleException> Exceptions,
        IReadOnlyList<DoctorPracticeSegment> Segments,
        IReadOnlyList<DoctorPracticeVisitType> VisitTypes,
        IReadOnlyList<DoctorPracticeSegmentVisitTypePrice> Prices,
        bool AdvancedScheduling);

    private sealed record PublicDoctorRecord(Guid Id, string NameAr, string? NameEn, string? ProfileImageMediaKey, string? Bio);

    private sealed record PublicCatalog(
        IReadOnlyDictionary<Guid, PublicDoctorRecord> Doctors,
        IReadOnlyList<PracticeRecord> Practices,
        IReadOnlyDictionary<Guid, SearchConfiguration> Configurations,
        IReadOnlySet<Guid> LogoPractices,
        ILookup<Guid, RecurringPracticePeriod> Periods,
        ILookup<Guid, PracticeScheduleOverride> Exceptions,
        ILookup<Guid, SearchSegment> Segments,
        ILookup<Guid, SearchVisitType> VisitTypes,
        ILookup<Guid, SearchPrice> Prices,
        DateTime NowUtc,
        IReadOnlyDictionary<Guid, IReadOnlyList<PublicDoctorSpecializationResponse>> Specializations);

    private sealed record SearchConfiguration(Guid PracticeId, string TimeZoneId, bool AllowOnlineBooking, int? MaximumDailyPatients);
    private sealed record SearchSegment(Guid PracticeId, Guid Id, bool IsDefault, int? ReservedDailyQuota, int? QuotaReleaseBeforeMinutes);
    private sealed record SearchVisitType(Guid Id, DoctorPracticeVisitTypeCode Type);
    private sealed record SearchPrice(Guid SegmentId, Guid VisitTypeId, decimal Price);

    private sealed record BuiltPractice(
        PublicPracticeResponse Response,
        DateTimeOffset? NextAvailableUtc,
        bool MatchesLocation);

    private sealed record NextSlot(DateOnly Date, TimeOnly Time, bool IsToday, DateTimeOffset Utc);
}
