-- Sample data for testing RagApp's "Database" source.
-- Loads into the app's own database, in a separate 'shop' schema so it never touches the
-- app's tables (public.settings, public.sources, public.chunks). Re-runnable: drops and recreates.
--
--   psql -h localhost -U postgres -d ragapp -f samples/sample-shop.sql
--
-- Then in the app (Sources -> Database), use connection string
--   Host=localhost;Database=ragapp;Username=postgres;Password=<your password>
-- and schema-qualified queries, e.g.  SELECT name, price, stock, description FROM shop.products

CREATE SCHEMA IF NOT EXISTS shop;
SET search_path TO shop;

DROP TABLE IF EXISTS order_items, orders, customers, products CASCADE;

CREATE TABLE products(
    id          SERIAL PRIMARY KEY,
    name        TEXT NOT NULL,
    category    TEXT NOT NULL,
    brand       TEXT NOT NULL,
    price       NUMERIC(10,2) NOT NULL,
    stock       INT NOT NULL,
    warranty_months INT NOT NULL,
    description TEXT NOT NULL
);

CREATE TABLE customers(
    id        SERIAL PRIMARY KEY,
    name      TEXT NOT NULL,
    city      TEXT NOT NULL,
    email     TEXT NOT NULL,
    joined_on DATE NOT NULL,
    tier      TEXT NOT NULL,
    notes     TEXT NOT NULL
);

CREATE TABLE orders(
    id          SERIAL PRIMARY KEY,
    customer_id INT NOT NULL REFERENCES customers(id),
    ordered_on  DATE NOT NULL,
    status      TEXT NOT NULL,
    delivery_city TEXT NOT NULL
);

CREATE TABLE order_items(
    order_id   INT NOT NULL REFERENCES orders(id),
    product_id INT NOT NULL REFERENCES products(id),
    quantity   INT NOT NULL,
    unit_price NUMERIC(10,2) NOT NULL,
    PRIMARY KEY (order_id, product_id)
);

INSERT INTO products(name, category, brand, price, stock, warranty_months, description) VALUES
('AeroBook 14 Laptop',          'Laptops',     'Nimbus',    58999.00, 12, 12, 'Lightweight 14-inch laptop, 1.2 kg, Intel Core i5, 16 GB RAM, 512 GB SSD, 10-hour battery.'),
('AeroBook 16 Pro Laptop',      'Laptops',     'Nimbus',    94999.00,  5, 24, '16-inch laptop for developers, Core i7, 32 GB RAM, 1 TB SSD, RTX 4050 graphics.'),
('StudyMate 15 Laptop',         'Laptops',     'Orbit',     34999.00, 20, 12, 'Budget 15.6-inch laptop for students, Ryzen 3, 8 GB RAM, 256 GB SSD.'),
('PixelView 27 Monitor',        'Monitors',    'Lumina',    18499.00,  9, 36, '27-inch 1440p IPS monitor, 75 Hz, height-adjustable stand, USB-C with 65 W charging.'),
('PixelView 24 Monitor',        'Monitors',    'Lumina',     9999.00, 25, 36, '24-inch 1080p IPS monitor with thin bezels, ideal for dual-screen setups.'),
('GamerEdge 32 Curved Monitor', 'Monitors',    'Vortex',    32999.00,  3, 24, '32-inch curved 165 Hz gaming monitor with 1 ms response time.'),
('SilentType Keyboard',         'Accessories', 'Keyco',      2499.00, 60, 12, 'Wireless low-profile keyboard with quiet keys, works with three devices.'),
('ClickPro Mechanical Keyboard','Accessories', 'Keyco',      5499.00, 18, 24, 'Mechanical keyboard with brown switches, RGB backlight, detachable USB-C cable.'),
('GlideMouse Wireless',         'Accessories', 'Keyco',      1299.00, 80, 12, 'Ergonomic wireless mouse, silent clicks, 18-month battery life on one AA cell.'),
('BassBuds Earbuds',            'Audio',       'SoundWave',  3999.00, 40, 12, 'Wireless earbuds with active noise cancellation and 30-hour total battery.'),
('StudioMax Headphones',        'Audio',       'SoundWave', 12999.00,  7, 24, 'Over-ear headphones with ANC, 40-hour battery, foldable design with hard case.'),
('BoomCube Speaker',            'Audio',       'SoundWave',  4499.00, 15, 12, 'Waterproof (IP67) portable Bluetooth speaker, 12 hours of playback.'),
('PowerHub 10-in-1 Dock',       'Accessories', 'Linkly',     6999.00, 11, 18, 'USB-C dock with dual HDMI, Ethernet, SD card reader and 100 W pass-through charging.'),
('SwiftCharge 65W Charger',     'Accessories', 'Linkly',     2299.00, 55, 12, 'GaN USB-C charger, 65 W, charges a laptop and phone at the same time.'),
('VaultDrive 2TB SSD',          'Storage',     'DataCore',   9499.00, 14, 60, 'Portable 2 TB NVMe SSD, up to 1050 MB/s, shock resistant aluminium body.'),
('VaultDrive 1TB SSD',          'Storage',     'DataCore',   5999.00,  0, 60, 'Portable 1 TB NVMe SSD, up to 1050 MB/s. Currently out of stock.'),
('ClearCam HD Webcam',          'Accessories', 'Lumina',     3299.00, 22, 12, '1080p webcam with dual microphones and a privacy shutter.'),
('ErgoLift Laptop Stand',       'Accessories', 'Orbit',      1799.00, 35, 6,  'Aluminium laptop stand with six height levels, folds flat for travel.'),
('TabNote 11 Tablet',           'Tablets',     'Nimbus',    27999.00,  8, 12, '11-inch tablet with stylus support, 128 GB storage, great for note taking.'),
('MeshNet Wi-Fi 6 Router',      'Networking',  'Linkly',     7999.00, 10, 24, 'Wi-Fi 6 mesh router covering up to 2500 sq ft, parental controls in the app.');

INSERT INTO customers(name, city, email, joined_on, tier, notes) VALUES
('Aarav Mehta',     'Mumbai',    'aarav.mehta@example.com',     '2023-02-14', 'Gold',   'Prefers delivery after 6 pm. Buys mostly laptops and accessories for his design studio.'),
('Priya Nair',      'Bengaluru', 'priya.nair@example.com',      '2022-11-03', 'Platinum','Software team lead; orders equipment for her team every quarter.'),
('Rohan Verma',     'Lucknow',   'rohan.verma@example.com',     '2024-06-21', 'Silver', 'College student. Asked about student discounts.'),
('Sneha Kapoor',    'Delhi',     'sneha.kapoor@example.com',    '2023-08-09', 'Gold',   'Returned a monitor once because of a dead pixel; replacement was accepted.'),
('Vikram Singh',    'Jaipur',    'vikram.singh@example.com',    '2021-05-30', 'Platinum','Gamer. Interested in high refresh rate monitors and mechanical keyboards.'),
('Ananya Iyer',     'Chennai',   'ananya.iyer@example.com',     '2024-01-17', 'Silver', 'Works from home; set up a dual monitor desk.'),
('Karan Malhotra',  'Pune',      'karan.malhotra@example.com',  '2022-03-25', 'Gold',   'Runs a small office of 8 people; interested in networking gear.'),
('Meera Joshi',     'Ahmedabad', 'meera.joshi@example.com',     '2025-02-02', 'Bronze', 'First order was a tablet for her daughter.'),
('Arjun Reddy',     'Hyderabad', 'arjun.reddy@example.com',     '2023-12-11', 'Silver', 'Photographer; needs fast portable storage for camera backups.'),
('Fatima Sheikh',   'Kolkata',   'fatima.sheikh@example.com',   '2024-09-05', 'Bronze', 'Asked for gift wrapping on her headphone order.');

INSERT INTO orders(customer_id, ordered_on, status, delivery_city) VALUES
(1,  '2026-10-02', 'Delivered',  'Mumbai'),
(2,  '2026-10-15', 'Delivered',  'Bengaluru'),
(2,  '2026-12-01', 'Shipped',    'Bengaluru'),
(3,  '2026-11-20', 'Delivered',  'Lucknow'),
(4,  '2026-09-12', 'Returned',   'Delhi'),
(4,  '2026-09-25', 'Delivered',  'Delhi'),
(5,  '2026-11-28', 'Delivered',  'Jaipur'),
(6,  '2026-12-05', 'Processing', 'Chennai'),
(7,  '2026-10-30', 'Delivered',  'Pune'),
(8,  '2026-12-10', 'Shipped',    'Ahmedabad'),
(9,  '2026-12-14', 'Processing', 'Hyderabad'),
(10, '2026-12-18', 'Cancelled',  'Kolkata');

INSERT INTO order_items(order_id, product_id, quantity, unit_price) VALUES
(1,  1, 1, 58999.00), (1,  9, 1, 1299.00), (1, 18, 1, 1799.00),
(2,  2, 3, 94999.00), (2, 13, 3, 6999.00),
(3,  4, 4, 18499.00),
(4,  3, 1, 34999.00), (4,  7, 1, 2499.00),
(5,  4, 1, 18499.00),
(6,  4, 1, 18499.00),
(7,  6, 1, 32999.00), (7,  8, 1, 5499.00),
(8,  5, 2, 9999.00),  (8, 17, 1, 3299.00),
(9, 20, 2, 7999.00),  (9, 14, 4, 2299.00),
(10, 19, 1, 27999.00),
(11, 15, 2, 9499.00),
(12, 11, 1, 12999.00);
