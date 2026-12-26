namespace EdgeTech.API.Models.DTOs;

// Auth DTOs
public record RegisterRequest(string Email, string Password, string FirstName, string LastName, string? Phone = null, string? District = null, string? Address = null);
/// <summary>What a signed-in user can change about themselves: name and delivery details.</summary>
public record UpdateProfileRequest(string FirstName, string LastName, string? Phone, string? District, string? Address);
public record LoginRequest(string Email, string Password);
public record AuthResponse(string Token, string RefreshToken, DateTime Expires, UserDto User);
public record UserDto(string Id, string Email, string FirstName, string LastName, string Role, string? Phone = null, string? District = null, string? Address = null)
{
    public static UserDto From(ApplicationUser u) => new(u.Id, u.Email, u.FirstName, u.LastName, u.Role, u.Phone, u.District, u.Address);
}
public record CreateUserRequest(string Email, string Password, string FirstName, string LastName, string Role);
public record UpdateUserRequest(string FirstName, string LastName, string Role, string? Phone = null, string? District = null, string? Address = null);
public record ChangeRoleRequest(string Role);

// Product DTOs
public record ProductDto(
    int Id, string Name, string Slug, string? Description, string? ShortDescription,
    decimal Price, decimal? DiscountPrice, string? SKU, int Stock,
    ProductAvailability Availability,
    bool IsFeatured, bool IsActive,
    int CategoryId, string CategoryName, string CategorySlug,
    int BrandId, string BrandName, string BrandSlug,
    string? PrimaryImageUrl,
    List<ProductImageDto> Images,
    List<ProductSpecDto> Specifications,
    double AverageRating, int ReviewCount,
    DateTime CreatedAt
);
public record ProductImageDto(int Id, string ImageUrl, bool IsPrimary, int DisplayOrder);
public record AddProductImageRequest(string ImageUrl);
public record ProductSpecDto(int Id, string Key, string Value, int DisplayOrder);
public record ProductListDto(
    int Id, string Name, string Slug, decimal Price, decimal? DiscountPrice,
    string? PrimaryImageUrl, int Stock, ProductAvailability Availability, bool IsFeatured,
    string CategoryName, string BrandName,
    double AverageRating = 0, int ReviewCount = 0,
    int CategoryId = 0, string CategorySlug = ""
);
public record CreateProductRequest(
    string Name, string? Description, string? ShortDescription,
    decimal Price, decimal? DiscountPrice, string? SKU, int Stock,
    int CategoryId, int BrandId, bool IsFeatured,
    List<CreateSpecRequest>? Specifications,
    ProductAvailability Availability = ProductAvailability.InStock
);
public record UpdateProductRequest(
    string Name, string? Description, string? ShortDescription,
    decimal Price, decimal? DiscountPrice, string? SKU, int? Stock, // null leaves the count alone
    int CategoryId, int BrandId, bool IsFeatured, bool IsActive,
    List<CreateSpecRequest>? Specifications,
    ProductAvailability Availability = ProductAvailability.InStock
);
public record CreateSpecRequest(string Key, string Value, int DisplayOrder);
public record ToggleFeaturedRequest(bool IsFeatured);
public record FacetDto(string Value, string Label, int Count);
public record ProductFacetsDto(List<FacetDto> Brands, List<FacetDto> Resolutions, List<FacetDto> Placements, decimal MinPrice, decimal MaxPrice);
public record StockItemDto(
    int Id, string Name, string Slug, string? Sku, string? ImageUrl, string CategoryName, string BrandName,
    int Stock, int LowStockLevel, ProductAvailability Availability, bool IsActive);
public record UpdateStockRequest(int? Stock = null, int? LowStockLevel = null, ProductAvailability? Availability = null);

// Category DTOs
public record CategoryDto(int Id, string Name, string Slug, string? Description, string? ImageUrl, int DisplayOrder, bool IsActive, int? ParentCategoryId, List<CategoryDto>? SubCategories, int? ProductCount = null);
public record CreateCategoryRequest(string Name, bool IsActive, int? ParentCategoryId = null, int? DisplayOrder = null);
public record UpdateCategoryRequest(string Name, bool IsActive, int? ParentCategoryId = null, int? DisplayOrder = null);

// Brand DTOs
public record BrandDto(int Id, string Name, string Slug, string? LogoUrl, string? Description, bool IsActive, int? ProductCount = null);
public record CreateBrandRequest(string Name, string? Description, string? LogoUrl);
public record UpdateBrandRequest(string Name, string? Description, string? LogoUrl, bool IsActive);

// Cart DTOs
public record CartItemDto(int Id, int ProductId, string ProductName, string? ImageUrl, decimal Price, decimal? DiscountPrice, int Quantity, int Stock);
public record CartDto(List<CartItemDto> Items, decimal Total);
public record AddToCartRequest(int ProductId, int Quantity);
public record UpdateCartItemRequest(int Quantity);

// Order DTOs
public record ShippingAddressDto(string FullName, string Phone, string Address, string City, string State, string PostalCode, string Country);
public record CustomerInfoDto(string FullName, string Email, string Phone);
public record PlaceOrderItemRequest(int ProductId, int Quantity);
public record PlaceOrderRequest(
    ShippingAddressDto ShippingAddress,
    string? Notes,
    string PaymentMethod,
    CustomerInfoDto Customer,
    List<PlaceOrderItemRequest> Items,
    bool IsEmi = false,
    int? EmiTenureMonths = null,
    string? EmiBank = null,
    List<PlaceOrderPackageRequest>? Packages = null,
    string? Fbp = null,
    string? Fbc = null,
    string? GaClientId = null,
    string? Gclid = null,
    List<PlaceOrderServiceRequest>? Services = null,
    DeliveryArea? DeliveryArea = null,
    decimal? ExpectedTotal = null, // the total the buyer saw; a different real total is refused, not charged
    Guid? LeadId = null
);
public record PlaceOrderServiceRequest(int ServiceId, int Quantity);
public record QuoteRequest(List<PlaceOrderItemRequest>? Items, List<PlaceOrderPackageRequest>? Packages, List<PlaceOrderServiceRequest>? Services);
/// <summary>Public order tracking: the order number and the phone number given at checkout.</summary>
public record TrackOrderRequest(string OrderNumber, string Phone);
public record RetryPaymentRequest(string PaymentMethod, string? Token, decimal ExpectedTotal, int? EmiTenureMonths = null, string? EmiBank = null);
public record SaveLeadRequest(
    string? Phone, string? Name, string? Address, string? District, DeliveryArea? DeliveryArea,
    List<PlaceOrderItemRequest>? Items, List<PlaceOrderPackageRequest>? Packages, List<PlaceOrderServiceRequest>? Services);
public record VerifyPaymentRequest(
    string PaymentMethod,
    string? TransactionId,
    string? GatewayReference,
    decimal? PaidAmount,
    bool IsSuccessful = true,
    string? Status = null,
    string? Message = null
);
public record OrderDto(
    int Id,
    string? OrderNumber,
    OrderStatus Status,
    decimal TotalAmount,
    CustomerInfoDto Customer,
    ShippingAddressDto ShippingAddress,
    string? Notes,
    string? AdminNotes,
    string? PaymentMethod,
    DateTime CreatedAt,
    List<OrderItemDto> Items,
    bool IsEmi = false,
    int? EmiTenureMonths = null,
    int EmiCompletedMonths = 0,
    decimal? EmiMonthlyAmount = null,
    string? EmiBank = null,
    List<OrderPackageDto>? Packages = null,
    List<OrderServiceDto>? Services = null,
    decimal CodCharge = 0,
    PaymentStatus PaymentStatus = PaymentStatus.Pending,
    DeliveryArea? DeliveryArea = null,
    decimal DeliveryCharge = 0
);
public record OrderItemDto(int Id, int ProductId, string ProductName, string? ImageUrl, decimal UnitPrice, int Quantity);
public record UpdateOrderStatusRequest(OrderStatus Status);
public record UpdateOrderAdminRequest(
    OrderStatus Status,
    string? Notes,
    string? AdminNotes,
    int? EmiCompletedMonths = null,
    int? EmiTenureMonths = null
);

// Review DTOs
public record CreateReviewRequest(int Rating, string? Comment);
public record ReviewDto(int Id, string UserId, string UserName, int Rating, string? Comment, DateTime CreatedAt);

// Package Builder DTOs
public record PackageSlotDefinition(string SlotKey, string Label, string Description, string CategorySlug, string Icon);
public record PackageBuildDto(int Id, string Name, decimal TotalPrice, DateTime CreatedAt, List<PackageComponentDto> Components);
public record PackageComponentDto(string SlotKey, int ProductId, string ProductName, string? ImageUrl, decimal Price, int Quantity);
public record SavePackageRequest(string Name, List<SaveComponentRequest> Components);
public record SaveComponentRequest(string SlotKey, int ProductId, int Quantity);

// Admin Package (bundle) DTOs
public record PackageItemDto(string SlotKey, int ProductId, string ProductName, string? ImageUrl, decimal UnitPrice, int Quantity, int Stock, ProductAvailability Availability = ProductAvailability.InStock);
public record PackageDto(
    int Id, string Name, string? Description, string? ImageUrl, bool IsActive, bool IsFeatured,
    decimal RegularPrice, decimal PackagePrice,
    List<PackageItemDto> Items, DateTime UpdatedAt);
public record SavePackageItemRequest(string SlotKey, int ProductId, int Quantity);
public record CreatePackageRequest(string Name, string? Description, string? ImageUrl, bool? IsActive, bool IsFeatured, decimal RegularPrice, decimal PackagePrice, List<SavePackageItemRequest> Items);
public record UpdatePackageRequest(string Name, string? Description, string? ImageUrl, bool IsActive, bool IsFeatured, decimal RegularPrice, decimal PackagePrice, List<SavePackageItemRequest> Items);
public record PlaceOrderPackageRequest(int PackageId, int Quantity);
public record OrderPackageItemDto(int ProductId, string ProductName, string? ImageUrl, int Quantity, decimal UnitPrice);
public record OrderPackageDto(int PackageId, string Name, decimal RegularPrice, decimal PackagePrice, int Quantity, List<OrderPackageItemDto> Items);
public record OrderServiceDto(int ServiceId, string Name, string? ImageUrl, decimal UnitPrice, int Quantity, bool IsPerUnit);

// Pagination
public record PagedResult<T>(List<T> Items, int TotalCount, int Page, int PageSize, int TotalPages);

// Services
public record ServiceItemDto(
    int Id, string Name, List<string> Images, decimal Price, string? ShortDescription,
    string? Description, bool IsPerUnit, bool IsActive, int DisplayOrder
);
public record CreateServiceItemRequest(
    string Name, string? Description, List<string>? Images = null, decimal Price = 0,
    string? ShortDescription = null, bool IsPerUnit = false, bool IsActive = true, int DisplayOrder = 0
);
public record UpdateServiceItemRequest(
    string Name, string? Description, bool IsActive, List<string>? Images = null,
    decimal Price = 0, string? ShortDescription = null, bool IsPerUnit = false, int DisplayOrder = 0
);

// Product groups
public record ProductGroupDto(int Id, string Key, string Name, bool IsActive, List<int> ProductIds, DateTime UpdatedAt);
public record ProductGroupWithProductsDto(int Id, string Key, string Name, bool IsActive, DateTime UpdatedAt, List<ProductListDto> Products);
public record CreateProductGroupRequest(string Key, string Name, bool IsActive, List<int> ProductIds);
public record UpdateProductGroupRequest(string Name, bool IsActive, List<int> ProductIds);

// Upload
public record UploadResponse(string Url);

// Feedback & Support DTOs
public record CreateFeedbackRequest(
    string? Name,
    string? Email,
    string? Phone,
    string? Category,
    string Subject,
    string Message,
    int? Rating
);

public record FeedbackDto(
    int Id,
    string? Name,
    string? Email,
    string? Phone,
    string Category,
    string Subject,
    string Message,
    int? Rating,
    string Status,
    string? AdminNotes,
    DateTime CreatedAt,
    DateTime? UpdatedAt
);

public record UpdateFeedbackStatusRequest(
    string Status,
    string? AdminNotes
);
