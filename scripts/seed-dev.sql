-- Dev seed: two active tenants. Run against ridepass_dev.
-- Safe to re-run: ON CONFLICT DO NOTHING on subdomain.

-- Seeded tenants are pinned to Stripe: they have no Finix merchant, and the e2e suite pays with Stripe test cards.
INSERT INTO tenant (subdomain, display_name, status, payment_processor) VALUES
    ('acme',      'Acme MX Park',        'active', 'stripe'),
    ('foothills', 'Foothills Bike Park', 'active', 'stripe')
ON CONFLICT (subdomain) DO NOTHING;

SELECT id, subdomain, display_name, status FROM tenant ORDER BY subdomain;
