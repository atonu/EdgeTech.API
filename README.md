# EdgeTech API

The backend for the EdgeTechBD store (https://edgetech.com.bd). The web app in the `edgetech-web` repo calls it at `/api`.

- **Stack:** ASP.NET Core 9, MongoDB, JWT authentication, SixLabors.ImageSharp, Azure Blob Storage, SSLCommerz and the Meta Conversions API.
- **Access levels:**
  - **Public:** no sign-in needed.
  - **User:** any signed-in account.
  - **Admin:** the Admin role.

## Features

### Catalog
- **Products** (`/api/products`):
  - list with filters, sorting and paging;
  - filter facets (`/facets`) and featured products (`/featured`);
  - product details by slug;
  - reviews: read is public, posting needs a user.
- **Managing products (admin):**
  - create, edit and delete, and mark as featured;
  - upload images (converted to WebP at quality 85), set the main image, delete images;
  - availability can be set by hand, or switches to Out of stock automatically when stock reaches 0.
- **Categories and brands** (`/api/categories`, `/api/brands`): public lists; admins create, edit and delete.
- **Packages** (`/api/packages`, admin: `/api/admin/packages`): bundles of products.
- **Services** (`/api/services`, admin: `/api/admin/services`).
- **Homepage product groups** (`/api/product-groups/home`, admin: `/api/admin/product-groups`).
- **Stock (admin)** (`/api/admin/stock`): stock list with quick updates.
- **Package builder** (`/api/package-builder`):
  - the slots to fill;
  - save a build and list your saved builds;
  - add a build to the cart.

### Orders and payments
- **Price quote** (`POST /api/orders/quote`):
  - delivery charge inside or outside Dhaka (`/api/delivery-rates`);
  - 1% Cash on Delivery charge;
  - flags lines that are out of stock.
- **Place an order** (`POST /api/orders`):
  - works for guests and users, and only In stock products can be ordered;
  - order numbers are `ET-000001` and up;
  - packages and services are saved as order lines;
  - the abandoned-checkout lead is removed;
  - a Meta Purchase event is queued.
- **SSLCommerz online payment** (card, bKash, Nagad or Rocket, EMI):
  - creates a payment session;
  - the success, fail and cancel callbacks and the IPN listener (`/api/payments/sslcommerz/*`) validate every payment against the amount expected;
  - a failed online payment cancels the order and returns its stock, except on Cash on Delivery orders.
- **Retry or pay later** (`/api/orders/{orderNumber}/retry`):
  - try a failed payment again with another method;
  - pay a Cash on Delivery order online, which drops the cash charge.
- **My orders (user):** `GET /api/orders` and `GET /api/orders/{id}`.
- **Invoices** (`GET /api/orders/invoice`); admins edit the invoice settings (`/api/invoice-settings`).
- **Order tracking** (`POST /api/orders/track`):
  - for guests, with the order number and checkout phone;
  - returns only the status and products;
  - limited to 60 tries per minute.
- **Order management (admin):**
  - list all orders, change the status (Placed, Verified, In progress, Done, Cancelled);
  - edit order details and EMI progress;
  - verify a payment with SSLCommerz.
- **Abandoned checkout leads** (`/api/leads/{id}`): the checkout saves the buyer's details and cart while they type, limited to 60 requests per minute.

### Accounts
- **Sign up and log in** (`/api/auth`), returning a JWT. Sign-up takes an optional phone, district and address.
- **Profile** (`GET`/`PUT /api/auth/me`): read and edit your name and address.
- **Cart** (`/api/cart`): saved cart for users.
- **Recently viewed** (`/api/recently-viewed`).
- **User management (admin)** (`/api/admin/users`):
  - create, edit and delete users, including their phone and address;
  - change roles.

### Content and marketing
- **Hero carousel and flash sale** (`/api/hero-carousel`).
- **Happy customers** (`/api/happy-customers`).
- **Policy pages** (`/api/policy-pages`): terms, privacy, refunds and so on. Admins edit fields and add or remove sections.
- **Feedback** (`/api/feedbacks`): anyone can send it; admins read it, set its status and delete it.
- **Image upload (admin)** (`/api/upload/image`): stored in Azure Blob Storage.
- **Meta Conversions API:** Purchase events are sent from a background queue.

## API docs

- **Swagger UI:** at `/swagger` on the API, for example http://localhost:5217/swagger.
- **OpenAPI spec:** at `/swagger/v1/swagger.json`. It's built from the controllers and their XML comments, so a new endpoint shows up without extra work, and a `///` summary on it adds a description.
- **Admin docs page:** on the web app at `/api-docs`, linked from the admin sidebar. It draws the same spec with Scalar, so an admin can send requests with their own token.

## Configuration

Settings live in `appsettings.json`:

- `MongoDb`, `Jwt`, `SslCommerz`, `Meta`, `Delivery`, `AzureBlobStorage` and `Frontend`.
- Keep secrets out of the repo. Locally they go in user-secrets, for example `SslCommerz:StoreId` and `SslCommerz:StorePassword`. In production they go in GitHub secrets.

## Running locally

```bash
dotnet watch run
```

The API runs at http://localhost:5217, with Swagger at `/swagger`. It needs MongoDB at `mongodb://localhost:27017`.

## Deploy

Pushing to `main` runs the GitHub Actions workflow, which deploys to OCI.
