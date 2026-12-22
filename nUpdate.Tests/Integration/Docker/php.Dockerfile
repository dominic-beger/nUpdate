FROM php:8.3-apache
RUN docker-php-ext-install mysqli && a2enmod headers ssl && a2ensite default-ssl
# Apache strips the Authorization header unless it is passed on explicitly.
RUN printf 'SetEnvIf Authorization "(.*)" HTTP_AUTHORIZATION=$1\n' > /etc/apache2/conf-enabled/authorization.conf
# Small limits make nupdate-transfer.php take uploads in several chunks. Below /limited/, Apache itself refuses larger
# requests with 413, as shared hosts with a low LimitRequestBody do. Like most hosts, it honours .htaccess files.
# Errors go to the log, as with php.ini-production: a warning in the response would break its headers.
RUN printf 'post_max_size = 1M\ndisplay_errors = Off\nlog_errors = On\n' > /usr/local/etc/php/conf.d/nupdate-limits.ini \
 && printf '<Directory /var/www/html>\n  AllowOverride All\n</Directory>\n<Location /limited/>\n  LimitRequestBody 524288\n</Location>\n' \
    > /etc/apache2/conf-enabled/nupdate.conf
