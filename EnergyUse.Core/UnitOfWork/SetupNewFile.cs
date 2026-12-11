using EnergyUse.Common.Enums;
using EnergyUse.Core.Context;
using EnergyUse.Core.Interfaces;
using EnergyUse.Core.Repositories;

namespace EnergyUse.Core.UnitOfWork;

public class SetupNewFile : IUnitOfWork
{
    private readonly EnergyUseContext _context;
            
    
    public RepoCalculationType CalculationTypeRepo;
    public RepoEnergyType EnergyTypeRepo;
    public RepoEnergySubType EnergySubTypeRepo;
    public RepoTariffGroup TarifGroupRepo;        
    public RepoCostCategories CostCategoriesRepo;
    public RepoAddress AddressRepo;
    public RepoMeter MeterRepo;

    public SetupNewFile(string dbFileName) : this(dbFileName, pooling: true)
    {
    }

    internal SetupNewFile(string dbFileName, bool pooling)
    {
        _context = new EnergyUseContext(dbFileName, initializeDatabase: true, pooling: pooling);
                               
        CalculationTypeRepo = new RepoCalculationType(_context);
        EnergyTypeRepo = new RepoEnergyType(_context);
        EnergySubTypeRepo = new RepoEnergySubType(_context);
        TarifGroupRepo = new RepoTariffGroup(_context);            
        CostCategoriesRepo = new RepoCostCategories(_context);
        AddressRepo = new RepoAddress(_context);
        MeterRepo = new RepoMeter(_context);
    }

    public long AddDefaultAddress(Models.Address template)
    {
        var groups = _context.TariffGroups.ToDictionary(group => group.TypeId, group => group.Id);
        var address = new Models.Address
        {
            Description = template.Description,
            PostalCode = template.PostalCode,
            City = template.City,
            Street = template.Street,
            HouseNumber = template.HouseNumber,
            SolarPanelsAvailable = template.SolarPanelsAvailable,
            TotalCapacity = template.TotalCapacity,
            SubsidyAmount = template.SubsidyAmount,
            SolarPurchaseAmount = template.SolarPurchaseAmount,
            DefaultAddress = true,
            DefaultTariffGroupId = groups[(int)TariffGroupType.EnergyCosts],
            GeneralTariffGroupId = groups[(int)TariffGroupType.GeneralCosts]
        };
        AddressRepo.Add(address);
        Complete();
        return address.Id;
    }

    public void AddDefaultCostCategories(IEnumerable<Models.CostCategory> categories)
    {
        var groups = _context.TariffGroups.ToDictionary(group => group.TypeId, group => group.Id);
        foreach (var category in categories)
        {
            _context.TariffGroupCostCategories.Add(new Models.TariffGroupCostCategory
            {
                TariffGroupId = groups[category.TariffGroupTypeId],
                CostCategory = category
            });
        }

        Complete();
    }

    public int Complete()
    {
        return _context.SaveChanges();
    }

    public bool HasChanges()
    {
        return _context.ChangeTracker.HasChanges();
    }

    public void CancelChanges()
    {
        EnergyTypeRepo.RejectChanges();
        AddressRepo.RejectChanges();
    }

    public void Dispose()
    {
        _context.Dispose();
    }
}